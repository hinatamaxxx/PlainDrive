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

    private static bool ProbeDriverInstalled()
    {
        EnsureDokanDllImportResolverRegistered();
        try
        {
            using var dokan = new Dokan(new NullLogger());
            return dokan.Version > 0 && dokan.DriverVersion > 0;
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
        if (OperationsForTesting.Value is { } testOps && testOps.TryGetValue(vaultId, out var ops))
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
    public static bool IsVaultTransferring(string vaultId) =>
        ActiveProviders.TryGetValue(vaultId, out var provider) && provider.IsTransferring;

    /// <summary>Whether any mounted virtual USB drive has active writes or queued pending RAM saves.</summary>
    public static bool AnyTransferring => ActiveProviders.Values.Any(static provider => provider.IsTransferring);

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
        if (SkipDriveIconRegistryForTesting.Value) return false;
        var upper = char.ToUpperInvariant(letter);
        if (upper is < 'D' or > 'Z') return false;
        try
        {
            var keyPath = $@"{EffectiveDrivesRegistryPath}\{upper}";
            using (var existing = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                if (existing is not null)
                {
                    var isOurs = existing.GetValue(ManagedMarkerValueName) is int marker && marker == 1;
                    if (!isOurs && (existing.ValueCount > 0 || existing.SubKeyCount > 0))
                        return false;
                }
            }
            using var letterKey = Registry.CurrentUser.CreateSubKey(keyPath);
            letterKey.SetValue(ManagedMarkerValueName, 1, RegistryValueKind.DWord);
            using var iconKey = letterKey.CreateSubKey("DefaultIcon");
            iconKey.SetValue("", $"\"{AppIcon.IconFile}\",0", RegistryValueKind.String);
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
        if (SkipDriveIconRegistryForTesting.Value) return false;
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
        if (SkipDriveIconRegistryForTesting.Value) return;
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
        ex.ErrorStatus is DokanStatus.DriveLetterError or DokanStatus.MountError or DokanStatus.MountPointError;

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
            catch (IOException ioEx) when (lastDokanEx is not null)
            {
                throw new IOException(ioEx.Message, lastDokanEx);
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
            _dokan = new Dokan(new NullLogger());
            var letter = MountWithFallbackCore(
                _preferredDriveLetter,
                CurrentOccupiedDriveMaskUnlocked,
                c => ReservedLetters.Add(c),
                c => { lock (MountGate) ReservedLetters.Remove(c); },
                c =>
                {
                    var mountPoint = $"{c}:\\";
                    _instance = new DokanInstanceBuilder(_dokan)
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
            try { _dokan?.Dispose(); } catch (Exception) { }
            _dokan = null;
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
        foreach (var c in ReservedLetters)
            if (c is >= 'A' and <= 'Z') mask |= 1u << (c - 'A');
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

        if (_dokan is { } dokan)
        {
            _dokan = null;
            try { dokan.Dispose(); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{AppLog.Redacted(_vaultId)}: Dokan dispose failed: {AppLog.Describe(error)}");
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

    private sealed class PendingSave(long id, string vaultPath, byte[] plaintext, byte[] sha256, VaultEntry? expectedEntry, DateTime? modifiedUtc, bool conflictCopyOnly = false, bool failureNotified = false, Exception? lastError = null)
    {
        public long Id { get; } = id;
        public string VaultPath { get; } = vaultPath;
        public byte[] Plaintext { get; } = plaintext;
        public byte[] Sha256 { get; } = sha256;
        public VaultEntry? ExpectedEntry { get; } = expectedEntry;
        public DateTime? ModifiedUtc { get; } = modifiedUtc;
        public bool ConflictCopyOnly { get; set; } = conflictCopyOnly;
        public bool Removed { get; set; }
        public bool Sending { get; set; }
        public bool FailureNotified { get; set; } = failureNotified;
        public Exception? LastError { get; set; } = lastError;
        public DateTime LastAttemptUtc { get; set; } = DateTime.UtcNow;
        public string? AssignedConflictPath { get; set; }

        public void ZeroPlaintext() => CryptographicOperations.ZeroMemory(Plaintext);
    }

    private readonly IVaultBackend _vault;
    private readonly string _volumeLabel;
    private readonly string _vaultId;
    private readonly Func<CancellationToken, Task<(long Total, long Free)?>>? _quotaProvider;
    private readonly Action<string?>? _notifyDirectoryUpdated;
    private readonly CancellationToken _stop;
    private readonly DateTime _mountedUtc = DateTime.UtcNow;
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

    /// <summary>For unit tests: invokes <see cref="WriteSession.ZeroAndDisposeMemoryStream"/> directly.</summary>
    internal static void ZeroAndDisposeMemoryStreamForTesting(MemoryStream? stream) =>
        WriteSession.ZeroAndDisposeMemoryStream(stream);

    /// <summary>For unit tests: invokes <see cref="WriteSession.SetMemoryStreamLengthZeroingTail"/> directly.</summary>
    internal static void SetMemoryStreamLengthZeroingTailForTesting(MemoryStream stream, long newLength) =>
        WriteSession.SetMemoryStreamLengthZeroingTail(stream, newLength);

    /// <summary>For unit tests: invokes <see cref="WriteSession.EnsureRamCapacityZeroingOld"/> directly.</summary>
    internal static MemoryStream EnsureRamCapacityZeroingOldForTesting(MemoryStream stream, long requiredLength) =>
        WriteSession.EnsureRamCapacityZeroingOld(stream, requiredLength);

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

    internal static string ToVaultPath(string fileName) =>
        string.IsNullOrEmpty(fileName) || fileName == "\\" ? "" : DriveNameCodec.NormalizePath(fileName);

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

    private bool IsBlockedByMoveInFlightLocked(string vaultPath)
    {
        if (vaultPath.Length == 0) return false;
        foreach (var move in _movesInFlight)
        {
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

    private void BumpDirGenerationLocked(string dirPath) =>
        _dirGeneration[dirPath] = (_dirGeneration.TryGetValue(dirPath, out var current) ? current : 0L) + 1L;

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

    private bool ParentHasCaseCollision(string parentDir)
    {
        var dir = DriveNameCodec.NormalizePath(parentDir is "." ? "" : parentDir);
        lock (_dirCacheSync)
            return _dirCache.TryGetValue(dir, out var cached) && cached.HasCaseCollision;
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
                    oldExactKey = LeafName(existing.Path);
                copy.Remove(name);
                copy[name] = entry;

                var exactCopy = new Dictionary<string, VaultEntry>(cached.ByExactName, StringComparer.Ordinal);
                if (oldExactKey is { Length: > 0 } && !string.Equals(oldExactKey, name, StringComparison.Ordinal))
                    exactCopy.Remove(oldExactKey);
                if (exactCopy.Count != copy.Count - (exactCopy.ContainsKey(name) ? 0 : 1))
                {
                    foreach (var k in exactCopy.Keys.Where(k => !string.Equals(k, name, StringComparison.Ordinal) && string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToArray())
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

    private static Task WithTimeoutHeartbeatAsync(IDokanFileInfo info, Func<Task> work)
    {
        var task = work();
        return task.IsCompleted ? task : AwaitWithHeartbeatAsync(info, task);
    }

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

    private static async Task AwaitWithHeartbeatAsync(IDokanFileInfo info, Task task)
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
            await task.ConfigureAwait(false);
        }
        finally
        {
            lock (gate) stopped = true;
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private FileHandle RegisterHandle(string vaultPath, bool isDirectory, long fileSize, DateTime modifiedUtc, bool existedInVault, VaultEntry? expectedEntry = null, WriteSession? writeSession = null, bool hasDataOrDeleteAccess = false)
    {
        var id = Interlocked.Increment(ref _nextHandleId);
        var handle = new FileHandle(id, _vault, vaultPath, isDirectory, fileSize, modifiedUtc, existedInVault, _stop, expectedEntry, writeSession, hasDataOrDeleteAccess);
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

    // ---------------------------------------------------------------- IDokanOperations

    public NtStatus CreateFile(string fileName, DokanFileAccess access, FileShare share, FileMode mode, FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (fileName.Contains(':'))
            return DokanResult.FileNotFound;

        var vaultPath = ToVaultPath(fileName);
        if (vaultPath.Length == 0)
        {
            if (mode == FileMode.CreateNew) return DokanResult.FileExists;
            info.IsDirectory = true;
            info.Context = RegisterHandle("", isDirectory: true, 0, _mountedUtc, existedInVault: true);
            return DokanResult.Success;
        }

        try
        {
            return Sync(ct => CreateFileAsync(vaultPath, access, mode, info, ct));
        }
        catch (Exception error)
        {
            return MapError(error, vaultPath);
        }
    }

    private async Task<NtStatus> CreateFileAsync(string vaultPath, DokanFileAccess access, FileMode mode, IDokanFileInfo info, CancellationToken ct)
    {
        var (entry, parentExists, canonicalParent) = await LookupEntryAsync(vaultPath, ct).ConfigureAwait(false);
        if (!parentExists)
            return DokanResult.PathNotFound;
        var canonicalVaultPath = CombineCanonical(canonicalParent, LeafName(vaultPath));

        if (info.IsDirectory)
        {
            switch (mode)
            {
                case FileMode.CreateNew:
                    if (entry is not null) return DokanResult.FileExists;
                    if (!IsValidLeafName(canonicalVaultPath)) return NtStatus.ObjectNameInvalid;
                    lock (_activeWritesLock)
                    {
                        if (IsBlockedByMoveInFlightLocked(canonicalVaultPath))
                            return DokanResult.SharingViolation;
                    }
                    await _vault.AddDirectoryAsync(canonicalVaultPath, ct).ConfigureAwait(false);
                    var createdNewEntry = _vault.Index.Entries.TryGetValue(DriveNameCodec.NormalizePath(canonicalVaultPath), out var indexedNewDir)
                        ? indexedNewDir
                        : new VaultEntry(canonicalVaultPath, true, 0, DateTimeOffset.UtcNow);
                    UpsertCachedEntry(canonicalParent, createdNewEntry);
                    SeedEmptyDirectoryCache(createdNewEntry.Path);
                    info.Context = RegisterHandle(createdNewEntry.Path, isDirectory: true, 0, createdNewEntry.ModifiedUtc.UtcDateTime, existedInVault: true);
                    return DokanResult.Success;

                case FileMode.Open:
                    if (entry is null) return DokanResult.PathNotFound;
                    if (!entry.IsDirectory) return DokanResult.NotADirectory;
                    info.Context = RegisterHandle(entry.Path, isDirectory: true, 0, entry.ModifiedUtc.UtcDateTime, existedInVault: true);
                    return DokanResult.Success;

                case FileMode.OpenOrCreate:
                    if (entry is null)
                    {
                        if (!IsValidLeafName(canonicalVaultPath)) return NtStatus.ObjectNameInvalid;
                        lock (_activeWritesLock)
                        {
                            if (IsBlockedByMoveInFlightLocked(canonicalVaultPath))
                                return DokanResult.SharingViolation;
                        }
                        await _vault.AddDirectoryAsync(canonicalVaultPath, ct).ConfigureAwait(false);
                        var createdDirEntry = _vault.Index.Entries.TryGetValue(DriveNameCodec.NormalizePath(canonicalVaultPath), out var indexedDir)
                            ? indexedDir
                            : new VaultEntry(canonicalVaultPath, true, 0, DateTimeOffset.UtcNow);
                        UpsertCachedEntry(canonicalParent, createdDirEntry);
                        SeedEmptyDirectoryCache(createdDirEntry.Path);
                        info.Context = RegisterHandle(createdDirEntry.Path, isDirectory: true, 0, createdDirEntry.ModifiedUtc.UtcDateTime, existedInVault: true);
                        return DokanResult.Success;
                    }
                    if (!entry.IsDirectory) return DokanResult.NotADirectory;
                    info.Context = RegisterHandle(entry.Path, isDirectory: true, 0, entry.ModifiedUtc.UtcDateTime, existedInVault: true);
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
            info.Context = RegisterHandle(entry.Path, isDirectory: true, 0, entry.ModifiedUtc.UtcDateTime, existedInVault: true);
            return DokanResult.Success;
        }

        var wantsWrite = (access & (DokanFileAccess.WriteData | DokanFileAccess.AppendData | DokanFileAccess.GenericWrite | DokanFileAccess.GenericAll)) != 0;
        var hasDataOrDeleteAccess = (access & DataOrDeleteAccess) != 0;
        var requestsReadWriteOrDelete = hasDataOrDeleteAccess
            || mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate;
        var resolvedPath = entry?.Path ?? canonicalVaultPath;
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
                if (HasConflictingActiveWriteLocked(resolvedPath, expectedEntry)
                    || IsBlockedByMoveInFlightLocked(resolvedPath))
                    return DokanResult.SharingViolation;
            }
        }

        switch (mode)
        {
            case FileMode.Open:
                if (!existed) return DokanResult.FileNotFound;
                WriteSession? openWrite = null;
                if (wantsWrite)
                {
                    openWrite = TryCreateWriteSession(resolvedPath, existedInVault: true, existingSize: entry!.PlaintextSize, dirty: false, expectedEntry: expectedEntry);
                    if (openWrite is null) return DokanResult.SharingViolation;
                }
                if (requestsReadWriteOrDelete)
                {
                    lock (_activeWritesLock)
                    {
                        if (HasConflictingActiveWriteLocked(resolvedPath, expectedEntry, openWrite)
                            || IsBlockedByMoveInFlightLocked(resolvedPath))
                        {
                            openWrite?.Dispose();
                            return DokanResult.SharingViolation;
                        }
                        info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: openWrite, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                    }
                }
                else
                {
                    info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: openWrite, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                }
                return DokanResult.Success;

            case FileMode.CreateNew:
                if (existed) return DokanResult.FileExists;
                if (!IsValidLeafName(canonicalVaultPath)) return NtStatus.ObjectNameInvalid;
                var createNewSession = TryCreateWriteSession(canonicalVaultPath, existedInVault: false, existingSize: 0, dirty: true, expectedEntry: null);
                if (createNewSession is null) return DokanResult.SharingViolation;
                info.Context = RegisterHandle(canonicalVaultPath, isDirectory: false, 0, DateTime.UtcNow, existedInVault: false, expectedEntry: null, writeSession: createNewSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                return DokanResult.Success;

            case FileMode.Create:
                if (!existed && !IsValidLeafName(resolvedPath)) return NtStatus.ObjectNameInvalid;
                var createSession = TryCreateWriteSession(resolvedPath, existedInVault: existed, existingSize: 0, dirty: true, expectedEntry: expectedEntry);
                if (createSession is null) return DokanResult.SharingViolation;
                info.Context = RegisterHandle(resolvedPath, isDirectory: false, 0, DateTime.UtcNow, existedInVault: existed, expectedEntry: expectedEntry, writeSession: createSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                return existed ? DokanResult.AlreadyExists : DokanResult.Success;

            case FileMode.OpenOrCreate:
                if (existed)
                {
                    WriteSession? existingWrite = null;
                    if (wantsWrite)
                    {
                        existingWrite = TryCreateWriteSession(resolvedPath, existedInVault: true, existingSize: entry!.PlaintextSize, dirty: false, expectedEntry: expectedEntry);
                        if (existingWrite is null) return DokanResult.SharingViolation;
                    }
                    if (requestsReadWriteOrDelete)
                    {
                        lock (_activeWritesLock)
                        {
                            if (HasConflictingActiveWriteLocked(resolvedPath, expectedEntry, existingWrite)
                                || IsBlockedByMoveInFlightLocked(resolvedPath))
                            {
                                existingWrite?.Dispose();
                                return DokanResult.SharingViolation;
                            }
                            info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: existingWrite, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                        }
                    }
                    else
                    {
                        info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: existingWrite, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                    }
                    return DokanResult.AlreadyExists;
                }
                if (!IsValidLeafName(canonicalVaultPath)) return NtStatus.ObjectNameInvalid;
                var newSession = TryCreateWriteSession(canonicalVaultPath, existedInVault: false, existingSize: 0, dirty: true, expectedEntry: null);
                if (newSession is null) return DokanResult.SharingViolation;
                info.Context = RegisterHandle(canonicalVaultPath, isDirectory: false, 0, DateTime.UtcNow, existedInVault: false, expectedEntry: null, writeSession: newSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                return DokanResult.Success;

            case FileMode.Truncate:
                if (!existed) return DokanResult.FileNotFound;
                var truncateSession = TryCreateWriteSession(resolvedPath, existedInVault: true, existingSize: 0, dirty: true, expectedEntry: expectedEntry);
                if (truncateSession is null) return DokanResult.SharingViolation;
                info.Context = RegisterHandle(resolvedPath, isDirectory: false, 0, DateTime.UtcNow, existedInVault: true, expectedEntry: expectedEntry, writeSession: truncateSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                return DokanResult.Success;

            case FileMode.Append:
                if (!existed && !IsValidLeafName(canonicalVaultPath)) return NtStatus.ObjectNameInvalid;
                if (existed && entry!.PlaintextSize > RamBufferThreshold) return DokanResult.NotImplemented;
                var appendSession = TryCreateWriteSession(resolvedPath, existedInVault: existed, existingSize: entry?.PlaintextSize ?? 0, dirty: !existed, expectedEntry: expectedEntry);
                if (appendSession is null) return DokanResult.SharingViolation;
                if (existed && requestsReadWriteOrDelete)
                {
                    lock (_activeWritesLock)
                    {
                        if (HasConflictingActiveWriteLocked(resolvedPath, expectedEntry, appendSession)
                            || IsBlockedByMoveInFlightLocked(resolvedPath))
                        {
                            appendSession.Dispose();
                            return DokanResult.SharingViolation;
                        }
                        info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry!.PlaintextSize, entry.ModifiedUtc.UtcDateTime, existedInVault: true, expectedEntry: expectedEntry, writeSession: appendSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                    }
                }
                else
                {
                    info.Context = RegisterHandle(resolvedPath, isDirectory: false, entry?.PlaintextSize ?? 0, entry?.ModifiedUtc.UtcDateTime ?? DateTime.UtcNow, existedInVault: existed, expectedEntry: expectedEntry, writeSession: appendSession, hasDataOrDeleteAccess: hasDataOrDeleteAccess);
                }
                return existed ? DokanResult.AlreadyExists : DokanResult.Success;

            default:
                return DokanResult.AccessDenied;
        }
    }

    private WriteSession? TryCreateWriteSession(string vaultPath, bool existedInVault, long existingSize, bool dirty, VaultEntry? expectedEntry)
    {
        lock (_activeWritesLock)
        {
            if (IsBlockedByMoveInFlightLocked(vaultPath) || (dirty && HasConflictingActiveWriteLocked(vaultPath, expectedEntry)))
                return null;
            var session = new WriteSession(_vault, vaultPath, existedInVault, existingSize, dirty, expectedEntry, _streamingControl, _stop);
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
                session.UpdatePath(vaultPath);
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

        var vaultPath = ToVaultPath(fileName);
        try
        {
            if (info.Context is FileHandle handle)
            {
                if (handle.IsDirectory) return DokanResult.AccessDenied;
                var (status, count) = Sync(ct => WithTimeoutHeartbeatAsync(info, () => handle.ReadAsync(offset, buffer, ct)));
                bytesRead = count;
                return status;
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
        try
        {
            if (info.PagingIo && offset < 0) return DokanResult.InvalidParameter;
            var (status, written) = Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
            {
                await session.EnterGateAsync(ct).ConfigureAwait(false);
                try
                {
                    if (handle.IsCleanedUp) return (DokanResult.AccessDenied, 0);
                    if (session.IsFaulted) return (DokanResult.NotImplemented, 0);

                    ReadOnlyMemory<byte> payload = buffer;
                    var effectiveOffset = info.WriteToEndOfFile ? -1L : offset;
                    if (info.PagingIo)
                    {
                        var currentLen = session.CurrentLength;
                        if (offset >= currentLen)
                            return (DokanResult.Success, 0);
                        var allowed = (int)Math.Min(buffer.Length, currentLen - offset);
                        payload = buffer.AsMemory(0, allowed);
                        effectiveOffset = offset;
                    }

                    if (!TryClaimActiveWrite(handle, session))
                        return (DokanResult.SharingViolation, 0);

                    var (writeStatus, writeCount, readyForEagerCommit) = await session.WriteAsync(effectiveOffset, payload, info.PagingIo, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                    if (writeStatus != DokanResult.Success)
                    {
                        if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle))
                            ReleaseActiveWrite(session);
                        return (writeStatus, 0);
                    }

                    if (readyForEagerCommit)
                    {
                        await CommitSessionAsync(handle, session, info, keepRamForFurtherWrites: !session.IsStreaming, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                    }

                    return (DokanResult.Success, writeCount);
                }
                catch
                {
                    if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle))
                        ReleaseActiveWrite(session);
                    throw;
                }
                finally
                {
                    session.ExitGate();
                }
            }));
            bytesWritten = written;
            return status;
        }
        catch (Exception error)
        {
            return MapError(error, handle.VaultPath);
        }
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (length < 0) return DokanResult.InvalidParameter;
        if (info.Context is not FileHandle handle || handle.IsDirectory || handle.IsCleanedUp)
            return DokanResult.AccessDenied;

        var session = handle.EnsureWriteSession(_streamingControl, _stop);
        try
        {
            return Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
            {
                await session.EnterGateAsync(ct).ConfigureAwait(false);
                try
                {
                    if (handle.IsCleanedUp) return DokanResult.AccessDenied;
                    if (session.IsFaulted) return DokanResult.NotImplemented;
                    if (!TryClaimActiveWrite(handle, session)) return DokanResult.SharingViolation;
                    var status = await session.SetEndOfFileAsync(length, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                    if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle && !session.HasPreSizedReservation))
                        ReleaseActiveWrite(session);
                    return status;
                }
                catch
                {
                    if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle && !session.HasPreSizedReservation))
                        ReleaseActiveWrite(session);
                    throw;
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

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (length < 0) return DokanResult.InvalidParameter;
        if (info.Context is not FileHandle handle || handle.IsDirectory)
            return DokanResult.Success;
        if (handle.IsCleanedUp)
            return DokanResult.AccessDenied;

        if (handle.WriteSession is not null || length < handle.CurrentFileSize || length > RamBufferThreshold)
        {
            var session = handle.EnsureWriteSession(_streamingControl, _stop);
            try
            {
                return Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
                {
                    await session.EnterGateAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (handle.IsCleanedUp) return DokanResult.AccessDenied;
                        if (session.IsFaulted) return DokanResult.NotImplemented;
                        if (!TryClaimActiveWrite(handle, session)) return DokanResult.SharingViolation;
                        var status = await session.SetAllocationSizeAsync(length, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                        if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle && !session.HasPreSizedReservation))
                            ReleaseActiveWrite(session);
                        return status;
                    }
                    catch
                    {
                        if (session.IsFaulted || (!session.IsDirty && !session.IsStreaming && !session.HasCommittedOnHandle && !session.HasPreSizedReservation))
                            ReleaseActiveWrite(session);
                        throw;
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
        return DokanResult.Success;
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        if (info.Context is FileHandle { WriteSession: { } session } handle)
        {
            if (handle.IsCleanedUp) return DokanResult.AccessDenied;
            try
            {
                return Sync(ct => WithTimeoutHeartbeatAsync(info, async () =>
                {
                    await session.EnterGateAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (handle.IsCleanedUp) return DokanResult.AccessDenied;
                        if (session.IsFaulted) return DokanResult.NotImplemented;
                        if (session.HasPendingReorderChunks() || session.HasIncompletePreSizedRam() || session.HasIncompletePreSizedStream())
                        {
                            if (session.IsStreaming)
                            {
                                var pendingFlush = await session.FlushAsync(ct, gateAlreadyHeld: true).ConfigureAwait(false);
                                if (pendingFlush != DokanResult.Success && session.IsFaulted)
                                    ReleaseActiveWrite(session);
                                return pendingFlush;
                            }
                            return DokanResult.Success;
                        }
                        if (!session.IsStreaming && session.IsDirty)
                        {
                            await CommitSessionAsync(handle, session, info, keepRamForFurtherWrites: true, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                            return DokanResult.Success;
                        }
                        if (session.IsStreaming && session.IsDirty)
                        {
                            if (session.HasReachedDeclaredStreamEnd())
                            {
                                await CommitSessionAsync(handle, session, info, keepRamForFurtherWrites: false, ct, gateAlreadyHeld: true).ConfigureAwait(false);
                                return DokanResult.Success;
                            }
                            var streamFlush = await session.FlushAsync(ct, gateAlreadyHeld: true).ConfigureAwait(false);
                            if (streamFlush != DokanResult.Success && session.IsFaulted)
                                ReleaseActiveWrite(session);
                            return streamFlush;
                        }
                        var flushStatus = await session.FlushAsync(ct, gateAlreadyHeld: true).ConfigureAwait(false);
                        if (flushStatus != DokanResult.Success && session.IsFaulted)
                            ReleaseActiveWrite(session);
                        return flushStatus;
                    }
                    catch
                    {
                        if (session.IsFaulted)
                            ReleaseActiveWrite(session);
                        throw;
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
        return DokanResult.Success;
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
                var didCommit = await WithTimeoutHeartbeatAsync(info, () => session.CommitAsync(ct, keepRamForFurtherWrites, gateAlreadyHeld: true, computeSha256: trackSha256)).ConfigureAwait(false);
                if (!didCommit)
                {
                    if (session.IsFaulted)
                        throw new NotSupportedException("Write session is faulted.");
                    return;
                }
                var committedSha256 = session.ConsumeLastCommittedSha256();
                if (trackSha256)
                    ReconcilePendingSavesAfterCommit(committedPath, committedSha256);
                var normalizedPath = DriveNameCodec.NormalizePath(committedPath);
                var committedEntry = session.ConsumeLastCommittedEntry();
                if (committedEntry is null && _vault.Index.Entries.TryGetValue(normalizedPath, out var exactIndexed) && !exactIndexed.IsDirectory)
                    committedEntry = exactIndexed;
                if (committedEntry is null)
                    committedEntry = await _vault.CurrentFileAsync(committedPath, ct).ConfigureAwait(false);
                if (committedEntry is null)
                {
                    var leafName = SplitParent(committedPath).Name;
                    if (leafName.Length > 0)
                    {
                        var children = await _vault.ListChildrenNowAsync(parent, ct).ConfigureAwait(false);
                        committedEntry = children.FirstOrDefault(e => !e.IsDirectory && string.Equals(SplitParent(e.Path).Name, leafName, StringComparison.OrdinalIgnoreCase));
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
                            var deleted = Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DeleteEmptyDirectoryAsync(vaultPath, ct)));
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
                        var deleted = Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DeleteVersionAsync(vaultPath, expectedRev, ct)));
                        if (deleted)
                            RemoveCachedEntry(SplitParent(vaultPath).Parent, vaultPath);
                        else
                            InvalidateDirectory(SplitParent(vaultPath).Parent);
                    }
                    else
                    {
                        Sync(ct => WithTimeoutHeartbeatAsync(info, () => _vault.DeleteAsync(vaultPath, ct)));
                        RemoveCachedEntry(SplitParent(vaultPath).Parent, vaultPath);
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
                try
                {
                    Sync(ct => WithTimeoutHeartbeatAsync(info, () => ApplyPendingTimestampAsync(handle, ws, remainingUtc, ct)));
                }
                catch (Exception tsErr) when (tsErr is StorageConflictException or FileNotFoundException)
                {
                    InvalidateDirectory(SplitParent(vaultPath).Parent);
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
            if (_vaultId.Length > 0 && vaultPath.Length > 0)
            {
                ActivityLog.Shared.Add(new ActivityRecord(
                    _vaultId, ActivityKind.Failed, ActivityLog.NameOf(vaultPath, onPc: false),
                    vaultPath, IsDirectory: false, ActivityLog.ParentOf(vaultPath),
                    ActivityLog.Shared.Now, ErrorMessage: error.Message));
            }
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
                if (!pending.Removed && pending.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// R3-43: when a subsequent save to <paramref name="vaultPath"/> succeeds, discard any pending retry with identical
    /// SHA-256 (zeroing its RAM buffer), and mark any pending retry with different content as conflict-copy-only so the
    /// earlier edit is never lost and never overwrites the newer save.
    /// </summary>
    private void ReconcilePendingSavesAfterCommit(string vaultPath, byte[]? committedSha256)
    {
        List<PendingSave>? toZero = null;
        lock (_pendingSavesLock)
        {
            for (var i = _pendingSaves.Count - 1; i >= 0; i--)
            {
                var pending = _pendingSaves[i];
                if (pending.Removed || !pending.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (committedSha256 is not null && pending.Sha256.AsSpan().SequenceEqual(committedSha256))
                {
                    pending.Removed = true;
                    _pendingSaveBytes = Math.Max(0L, _pendingSaveBytes - pending.Plaintext.Length);
                    _pendingSaves.RemoveAt(i);
                    if (!pending.Sending)
                        (toZero ??= []).Add(pending);
                }
                else
                {
                    pending.ConflictCopyOnly = true;
                }
            }
        }
        if (toZero is not null)
        {
            foreach (var item in toZero)
                item.ZeroPlaintext();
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
        if (error is StorageConflictException or StorageFileChangedException or StorageItemGoneException) return false;
        if (error is FileNotFoundException or DirectoryNotFoundException) return false;
        if (error is StreamingSlotsExhaustedException) return true;
        return error is IOException;
    }

    private static bool IsRetainableNonTransientSaveError(Exception error) =>
        error is Google.DriveLimitException
            or UnauthorizedAccessException
            or Google.DriveApiException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized };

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
        if (_vaultId.Length > 0 && vaultPath.Length > 0)
        {
            ActivityLog.Shared.Add(new ActivityRecord(
                _vaultId, ActivityKind.Failed, ActivityLog.NameOf(vaultPath, onPc: false),
                vaultPath, IsDirectory: false, ActivityLog.ParentOf(vaultPath),
                ActivityLog.Shared.Now, ErrorMessage: error.Message));
        }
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
        out bool shouldNotify)
    {
        shouldNotify = false;
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        List<PendingSave>? toZero = null;
        var zeroIncoming = false;
        lock (_pendingSavesLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            long reclaimableBytes = 0;
            List<PendingSave>? retiredSameContent = null;
            foreach (var existing in _pendingSaves)
            {
                if (existing.Removed
                    || !existing.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase)
                    || !existing.Sha256.AsSpan().SequenceEqual(sha256))
                    continue;

                if (!existing.ConflictCopyOnly || conflictCopyOnly)
                {
                    if (conflictCopyOnly) existing.ConflictCopyOnly = true;
                    if (lastError is not null)
                    {
                        existing.LastError = lastError;
                        existing.LastAttemptUtc = DateTime.UtcNow;
                    }
                    if (failureNotified && !existing.FailureNotified)
                    {
                        existing.FailureNotified = true;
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
                        retired.Removed = true;
                        _pendingSaves.Remove(retired);
                        _pendingSaveBytes = Math.Max(0L, _pendingSaveBytes - retired.Plaintext.Length);
                        if (!retired.Sending)
                            (toZero ??= []).Add(retired);
                    }
                }

                foreach (var existing in _pendingSaves)
                {
                    if (!existing.Removed && existing.VaultPath.Equals(vaultPath, StringComparison.OrdinalIgnoreCase))
                        existing.ConflictCopyOnly = true;
                }

                var id = Interlocked.Increment(ref _nextPendingSaveId);
                _pendingSaves.Add(new PendingSave(id, vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly, failureNotified, lastError));
                _pendingSaveBytes += plaintext.Length;
                shouldNotify = failureNotified;
            }
        }

        if (zeroIncoming)
            CryptographicOperations.ZeroMemory(plaintext);
        if (toZero is not null)
        {
            foreach (var item in toZero)
                item.ZeroPlaintext();
        }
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
        var detached = ws.TryDetachRamForRescue(out var plaintext, out var sha256, out var expectedEntry, out var modifiedUtc);
        ws.Abort();

        if (!detached || plaintext is null || sha256 is null)
        {
            RecordSaveFailureAndNotify(vaultPath, error);
            return;
        }

        if (error is StorageConflictException or StorageFileChangedException or StorageItemGoneException or DirectoryNotFoundException)
        {
            var parentGone = error is StorageItemGoneException or DirectoryNotFoundException;
            if (!TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: parentGone, lastError: error, failureNotified: false, out _))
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
            return;
        }

        if (IsTransientSaveError(error, _stop))
        {
            if (TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: false, lastError: error, failureNotified: false, out _))
            {
                Console.Error.WriteLine($"Virtual USB drive cleanup deferred save to RAM retry queue ({AppLog.Redacted(vaultPath)}): {AppLog.Describe(error)}");
                return;
            }
            CryptographicOperations.ZeroMemory(plaintext);
            RecordSaveFailureAndNotify(vaultPath, error);
            return;
        }

        if (IsRetainableNonTransientSaveError(error))
        {
            if (TryEnqueuePendingSave(vaultPath, plaintext, sha256, expectedEntry, modifiedUtc, conflictCopyOnly: false, lastError: error, failureNotified: true, out var shouldNotify))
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

        for (var attempt = 0; attempt < 2; attempt++)
        {
            string? assignedPath;
            lock (_pendingSavesLock)
            {
                if (pending.Removed) return false;
                assignedPath = pending.AssignedConflictPath;
            }

            string? conflictPath = null;
            if (assignedPath is { Length: > 0 })
            {
                VaultEntry? existingAtAssigned = null;
                var assignedParentGone = false;
                var assignedParent = SplitParent(assignedPath).Parent;
                try
                {
                    if (assignedParent.Length > 0 && !await RemoteDirectoryExistsAsync(assignedParent, ct).ConfigureAwait(false))
                        assignedParentGone = true;
                    else
                        existingAtAssigned = await _vault.CurrentFileAsync(assignedPath, ct).ConfigureAwait(false);
                }
                catch (Exception missingErr) when (missingErr is DirectoryNotFoundException or StorageItemGoneException)
                {
                    assignedParentGone = true;
                }

                lock (_pendingSavesLock)
                {
                    if (pending.Removed) return false;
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

                        lock (_pendingSavesLock)
                        {
                            if (pending.Removed) return false;
                        }

                        if (matches)
                        {
                            var matchedParent = SplitParent(existingAtAssigned.Path).Parent;
                            UpsertCachedEntry(matchedParent, existingAtAssigned);
                            InvalidateDirectory(matchedParent);
                            _notifyDirectoryUpdated?.Invoke(matchedParent);
                            if (_vaultId.Length > 0)
                            {
                                ActivityLog.Shared.Add(new ActivityRecord(
                                    _vaultId, ActivityKind.Uploaded, ActivityLog.NameOf(existingAtAssigned.Path, onPc: false),
                                    existingAtAssigned.Path, IsDirectory: false, ActivityLog.ParentOf(existingAtAssigned.Path),
                                    ActivityLog.Shared.Now));
                            }
                            return true;
                        }
                    }
                }
            }

            if (conflictPath is null)
            {
                var saveParent = parent;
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
                catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or StorageItemGoneException)
                {
                    saveParent = "";
                    siblings = await _vault.ListChildrenNowAsync("", ct).ConfigureAwait(false);
                }

                lock (_pendingSavesLock)
                {
                    if (pending.Removed) return false;
                }

                var existingNames = siblings.Select(static e => LeafName(e.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var mark = Loc.F(" (このPCで変更 {0:yyyy-MM-dd HHmm})", DateTime.Now);
                var conflictName = ConflictNames.Free(fileName, mark, existingNames.Contains);
                conflictPath = saveParent.Length == 0 ? conflictName : saveParent + "/" + conflictName;

                lock (_pendingSavesLock)
                {
                    if (pending.Removed) return false;
                    pending.AssignedConflictPath = conflictPath;
                }
            }

            lock (_pendingSavesLock)
            {
                if (pending.Removed) return false;
            }

            using var ms = new MemoryStream(pending.Plaintext, writable: false);
            VaultEntry? saved;
            try
            {
                saved = await _vault.PutVersionEntryAsync(conflictPath, ms, expected: null, pending.ModifiedUtc, ct).ConfigureAwait(false);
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
            catch (Exception goneEx) when (goneEx is StorageItemGoneException or DirectoryNotFoundException)
            {
                lock (_pendingSavesLock)
                    pending.AssignedConflictPath = null;
                if (attempt == 0)
                    continue;
                throw;
            }

            var savedPath = saved?.Path ?? conflictPath;
            var savedParent = SplitParent(savedPath).Parent;
            if (saved is not null) UpsertCachedEntry(savedParent, saved);
            InvalidateDirectory(savedParent);
            _notifyDirectoryUpdated?.Invoke(savedParent);
            if (_vaultId.Length > 0)
            {
                ActivityLog.Shared.Add(new ActivityRecord(
                    _vaultId, ActivityKind.Uploaded, ActivityLog.NameOf(savedPath, onPc: false),
                    savedPath, IsDirectory: false, ActivityLog.ParentOf(savedPath),
                    ActivityLog.Shared.Now));
            }
            return true;
        }

        return false;
    }

    private async Task<bool> RemoteDirectoryExistsAsync(string dirPath, CancellationToken ct)
    {
        if (dirPath.Length == 0) return true;
        var (grandParent, dirName) = SplitParent(dirPath);
        var grandChildren = await _vault.ListChildrenNowAsync(grandParent, ct).ConfigureAwait(false);
        return grandChildren.Any(e => e.IsDirectory && string.Equals(LeafName(e.Path), dirName, StringComparison.OrdinalIgnoreCase));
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

    private void RemovePendingSaveAndZero(PendingSave target)
    {
        bool shouldZero;
        lock (_pendingSavesLock)
        {
            if (!target.Removed)
            {
                target.Removed = true;
                _pendingSaves.Remove(target);
                _pendingSaveBytes = Math.Max(0L, _pendingSaveBytes - target.Plaintext.Length);
            }
            shouldZero = !target.Sending;
        }
        if (shouldZero)
            target.ZeroPlaintext();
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
                    if (pending.Removed) continue;
                    if (respectBackoff
                        && pending.LastError is Google.DriveLimitException limit
                        && DateTime.UtcNow - pending.LastAttemptUtc < limit.WaitBeforeRetry)
                        continue;
                    pending.Sending = true;
                    pending.LastAttemptUtc = DateTime.UtcNow;
                    conflictOnly = pending.ConflictCopyOnly;
                }

                Interlocked.Increment(ref _pendingFlushing);
                try
                {
                    if (!conflictOnly)
                    {
                        VaultEntry? remote = null;
                        try
                        {
                            remote = await _vault.CurrentFileAsync(pending.VaultPath, ct).ConfigureAwait(false);
                        }
                        catch (Exception missingErr) when (missingErr is StorageItemGoneException or DirectoryNotFoundException)
                        {
                            conflictOnly = true;
                        }

                        lock (_pendingSavesLock)
                        {
                            if (pending.Removed) continue;
                            conflictOnly |= pending.ConflictCopyOnly;
                        }

                        if (!conflictOnly && remote is not null && remote.PlaintextSize == pending.Plaintext.Length)
                        {
                            // R3-117: Verify whether our edit already landed on the server (e.g. response lost in flight).
                            var matches = false;
                            try { matches = await RemoteMatchesSha256Async(remote, pending.Sha256, ct).ConfigureAwait(false); }
                            catch (Exception readErr) when (readErr is StorageFileChangedException or StorageConflictException or StorageItemGoneException or DirectoryNotFoundException or FileNotFoundException) { matches = false; }

                            lock (_pendingSavesLock)
                            {
                                if (pending.Removed) continue;
                                conflictOnly |= pending.ConflictCopyOnly;
                            }

                            if (matches)
                            {
                                var parent = SplitParent(remote.Path).Parent;
                                UpsertCachedEntry(parent, remote);
                                InvalidateDirectory(parent);
                                _notifyDirectoryUpdated?.Invoke(parent);
                                RemovePendingSaveAndZero(pending);
                                continue;
                            }
                        }

                        if (!conflictOnly)
                        {
                            var canOverwriteOriginal = pending.ExpectedEntry is null
                                ? remote is null
                                : remote is not null && IsSameExpectedVersion(remote, pending.ExpectedEntry);

                            if (canOverwriteOriginal && pending.ExpectedEntry is null)
                            {
                                var pendingParent = SplitParent(pending.VaultPath).Parent;
                                if (pendingParent.Length > 0)
                                {
                                    try
                                    {
                                        if (!await RemoteDirectoryExistsAsync(pendingParent, ct).ConfigureAwait(false))
                                            canOverwriteOriginal = false;
                                    }
                                    catch (Exception missingErr) when (missingErr is StorageItemGoneException or DirectoryNotFoundException or FileNotFoundException)
                                    {
                                        canOverwriteOriginal = false;
                                    }
                                }
                            }

                            if (canOverwriteOriginal)
                            {
                                lock (_pendingSavesLock)
                                {
                                    if (pending.Removed) continue;
                                    if (pending.ConflictCopyOnly) conflictOnly = true;
                                }

                                if (!conflictOnly)
                                {
                                    try
                                    {
                                        using var ms = new MemoryStream(pending.Plaintext, writable: false);
                                        var saved = await _vault.PutVersionEntryAsync(pending.VaultPath, ms, pending.ExpectedEntry, pending.ModifiedUtc, ct).ConfigureAwait(false);
                                        var savedPath = saved?.Path ?? pending.VaultPath;
                                        var parent = SplitParent(savedPath).Parent;
                                        if (saved is not null) UpsertCachedEntry(parent, saved);
                                        InvalidateDirectory(parent);
                                        _notifyDirectoryUpdated?.Invoke(parent);
                                        RemovePendingSaveAndZero(pending);
                                        continue;
                                    }
                                    catch (Exception conflictErr) when (conflictErr is StorageConflictException or StorageFileChangedException or StorageItemGoneException or DirectoryNotFoundException)
                                    {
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
                        lock (_pendingSavesLock)
                        {
                            if (pending.Removed) continue;
                        }
                        if (await TrySaveConflictCopyAsync(pending, ct).ConfigureAwait(false))
                            RemovePendingSaveAndZero(pending);
                    }
                }
                catch (OperationCanceledException error) when (Cancellation.IsRequested(error, ct) || Cancellation.IsRequested(error, _stop))
                {
                    lock (_pendingSavesLock)
                        pending.LastError ??= error;
                    break;
                }
                catch (Exception error) when ((IsTransientSaveError(error, ct) || error is StorageConflictException or StorageFileChangedException or StorageItemGoneException or DirectoryNotFoundException) && !Cancellation.IsRequested(error, _stop))
                {
                    // Transient error or conflict-copy name race persists: keep in RAM queue for the next retry cycle.
                    lock (_pendingSavesLock)
                    {
                        pending.LastError = error;
                        pending.LastAttemptUtc = DateTime.UtcNow;
                    }
                    Console.Error.WriteLine($"Virtual USB drive pending save retry deferred ({AppLog.Redacted(pending.VaultPath)}): {AppLog.Describe(error)}");
                }
                catch (Exception error) when (IsRetainableNonTransientSaveError(error) && !Cancellation.IsRequested(error, _stop))
                {
                    // Quota/permission failure: retain in RAM up to 64 MiB so user can recover, notifying only once.
                    bool shouldNotify;
                    lock (_pendingSavesLock)
                    {
                        pending.LastError = error;
                        pending.LastAttemptUtc = DateTime.UtcNow;
                        shouldNotify = !pending.FailureNotified;
                        if (shouldNotify) pending.FailureNotified = true;
                    }
                    if (shouldNotify)
                        RecordSaveFailureAndNotify(pending.VaultPath, error);
                }
                catch (Exception error)
                {
                    bool shouldNotify;
                    lock (_pendingSavesLock)
                    {
                        pending.LastError = error;
                        pending.LastAttemptUtc = DateTime.UtcNow;
                        shouldNotify = !pending.FailureNotified;
                        if (shouldNotify) pending.FailureNotified = true;
                    }
                    RemovePendingSaveAndZero(pending);
                    if (shouldNotify)
                        RecordSaveFailureAndNotify(pending.VaultPath, error);
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingFlushing);
                    bool shouldZero;
                    lock (_pendingSavesLock)
                    {
                        pending.Sending = false;
                        shouldZero = pending.Removed;
                    }
                    if (shouldZero)
                        pending.ZeroPlaintext();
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
        if (info.Context is not FileHandle handle) return;
        info.Context = null;
        _openHandles.TryRemove(handle.Id, out _);
        if (handle.WriteSession is { } session)
            ReleaseActiveWrite(session);
        handle.Dispose();
    }

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        fileInfo = default;
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        if (info.Context is FileHandle handle)
        {
            var handlePath = handle.VaultPath;
            if (handle.IsDirectory)
            {
                if (handlePath.Length == 0)
                {
                    fileInfo = new FileInformation
                    {
                        FileName = fileName,
                        Attributes = FileAttributes.Directory,
                        CreationTime = _mountedUtc,
                        LastAccessTime = _mountedUtc,
                        LastWriteTime = _mountedUtc,
                        Length = 0
                    };
                    return DokanResult.Success;
                }
                var dirModified = handle.ModifiedUtc;
                fileInfo = new FileInformation
                {
                    FileName = LeafName(handlePath),
                    Attributes = FileAttributes.Directory,
                    CreationTime = dirModified,
                    LastAccessTime = dirModified,
                    LastWriteTime = dirModified,
                    Length = 0
                };
                return DokanResult.Success;
            }
            if (handle.WriteSession is { } session && (session.IsDirty || session.IsStreaming || _activeWrites.ContainsKey(handlePath)))
            {
                var modified = session.EffectiveLastWriteUtc;
                fileInfo = new FileInformation
                {
                    FileName = LeafName(handlePath),
                    Attributes = FileAttributes.Normal,
                    CreationTime = modified,
                    LastAccessTime = modified,
                    LastWriteTime = modified,
                    Length = session.CurrentLength
                };
                return DokanResult.Success;
            }
            if (handle.ExistedInVault)
            {
                var (snapPath, snapSize, snapModified) = handle.SnapshotInfo();
                fileInfo = new FileInformation
                {
                    FileName = LeafName(snapPath),
                    Attributes = FileAttributes.Normal,
                    CreationTime = snapModified,
                    LastAccessTime = snapModified,
                    LastWriteTime = snapModified,
                    Length = snapSize
                };
                return DokanResult.Success;
            }
        }

        var vaultPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
        if (vaultPath.Length == 0)
        {
            fileInfo = new FileInformation
            {
                FileName = fileName,
                Attributes = FileAttributes.Directory,
                CreationTime = _mountedUtc,
                LastAccessTime = _mountedUtc,
                LastWriteTime = _mountedUtc,
                Length = 0
            };
            return DokanResult.Success;
        }

        try
        {
            var (entry, _, _) = Sync(ct => LookupEntryAsync(vaultPath, ct));
            if (entry is null) return DokanResult.FileNotFound;
            var ts = entry.ModifiedUtc.UtcDateTime;
            fileInfo = new FileInformation
            {
                FileName = LeafName(entry.Path),
                Attributes = entry.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
                CreationTime = ts,
                LastAccessTime = ts,
                LastWriteTime = ts,
                Length = entry.IsDirectory ? 0 : entry.PlaintextSize
            };
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, vaultPath);
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesWithPattern(fileName, "*", out files, info);

    public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files, IDokanFileInfo info)
    {
        files = [];
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        var dirPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
        try
        {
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
                var ts = session.EffectiveLastWriteUtc;
                list.Add(new FileInformation
                {
                    FileName = name,
                    Attributes = FileAttributes.Normal,
                    CreationTime = ts,
                    LastAccessTime = ts,
                    LastWriteTime = ts,
                    Length = session.CurrentLength
                });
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
                var ts = entry.ModifiedUtc.UtcDateTime;
                list.Add(new FileInformation
                {
                    FileName = name,
                    Attributes = entry.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
                    CreationTime = ts,
                    LastAccessTime = ts,
                    LastWriteTime = ts,
                    Length = entry.IsDirectory ? 0 : entry.PlaintextSize
                });
            }

            files = list;
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, dirPath);
        }
    }

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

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
        try
        {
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
            if (entry is null) return DokanResult.FileNotFound;
            if (entry.IsDirectory) return DokanResult.AccessDenied;
            return DokanResult.Success;
        }
        catch (Exception error)
        {
            return MapError(error, vaultPath);
        }
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;

        var vaultPath = info.Context is FileHandle ctxHandle ? ctxHandle.VaultPath : ToVaultPath(fileName);
        if (vaultPath.Length == 0) return DokanResult.AccessDenied;
        lock (_activeWritesLock)
        {
            if (IsBlockedByMoveInFlightLocked(vaultPath))
                return DokanResult.SharingViolation;
        }
        try
        {
            var (entry, _, _) = Sync(ct => LookupEntryAsync(vaultPath, ct));
            if (entry is null) return DokanResult.PathNotFound;
            if (!entry.IsDirectory) return DokanResult.NotADirectory;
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
            return MapError(error, vaultPath);
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
        if (info.Context is FileHandle { IsCleanedUp: true })
            return DokanResult.AccessDenied;

        var oldPath = info.Context is FileHandle moveCtx && moveCtx.VaultPath.Length > 0
            ? moveCtx.VaultPath
            : ToVaultPath(oldName);
        var newPath = ToVaultPath(newName);
        if (oldPath.Length == 0 || newPath.Length == 0)
            return DokanResult.AccessDenied;
        if (info.Context is not FileHandle { WriteSession: not null } && string.Equals(oldPath, newPath, StringComparison.Ordinal))
            return DokanResult.Success;

        try
        {
            return Sync(ct => WithTimeoutHeartbeatAsync(info, () => MoveFileAsync(oldPath, newPath, replace, info, ct)));
        }
        catch (Exception error)
        {
            return MapError(error, oldPath);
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
                        VaultEntry? prevSessionExpected;
                        VaultEntry? prevHandleExpected;
                        lock (_activeWritesLock)
                        {
                            if (HasConflictingActiveWriteLocked(newPath, destForNew, ownedUncommitted))
                                return DokanResult.SharingViolation;
                            prevSessionExpected = ownedUncommitted.ExpectedEntry;
                            prevHandleExpected = activeHandle.ExpectedEntry;
                            // Keep oldPath reserved alongside newPath while CommitSessionAsync runs so no concurrent CreateNew(oldPath) can steal it mid-commit.
                            ownedUncommitted.UpdatePath(newPath);
                            ownedUncommitted.UpdateExpectedEntry(destForNew);
                            _activeWrites[newPath] = ownedUncommitted;
                            activeHandle.UpdatePath(newPath);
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
                                    ownedUncommitted.UpdatePath(oldPath);
                                    ownedUncommitted.UpdateExpectedEntry(prevSessionExpected);
                                    activeHandle.UpdatePath(oldPath);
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
                        ownedUncommitted.UpdatePath(newPath);
                        _activeWrites[newPath] = ownedUncommitted;
                        if (info.Context is FileHandle activeHandle)
                            activeHandle.UpdatePath(newPath);
                    }
                    return DokanResult.Success;
                }

                var (source, _, _) = await LookupEntryAsync(oldPath, ct).ConfigureAwait(false);
                if (source is null) return DokanResult.FileNotFound;
                var expectedSourceObjectId = sourceExpectedEntry?.ObjectId is { Length: > 0 } expObjId
                    ? expObjId
                    : (source.ObjectId is { Length: > 0 } srcObjId ? srcObjId : null);
                if (_vault is PassthroughDriveBackend
                    && sourceExpectedEntry?.ObjectId is { Length: > 0 } boundSourceId
                    && source.ObjectId is { Length: > 0 } resolvedSourceId
                    && !string.Equals(resolvedSourceId, boundSourceId, StringComparison.Ordinal))
                {
                    InvalidateAllDirectories();
                    return DokanResult.FileNotFound;
                }

                if (source.IsDirectory)
                {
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
                        moved = _vault is PassthroughDriveBackend passthroughReplace && expectedSourceObjectId is not null
                            ? await passthroughReplace.ReplaceAsync(source.Path, newPath, targetVersion, expectedSourceObjectId, ct).ConfigureAwait(false)
                            : await _vault.ReplaceAsync(source.Path, newPath, targetVersion, ct).ConfigureAwait(false);
                        if (moved)
                        {
                            replacedExisting = true;
                        }
                        else
                        {
                            // PassthroughDriveBackend & LocalFolderPassthroughBackend implement ReplaceAsync; false means remote conflict or missing entry (never delete!).
                            if (_vault is PassthroughDriveBackend)
                                InvalidateAllDirectories();
                            if (_vault is PassthroughDriveBackend or LocalFolderPassthroughBackend)
                                return DokanResult.SharingViolation;

                            await _vault.DeleteAsync(dest.Path, ct).ConfigureAwait(false);
                            moved = await _vault.MoveAsync(source.Path, newPath, ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await _vault.DeleteAsync(dest.Path, ct).ConfigureAwait(false);
                        moved = _vault is PassthroughDriveBackend passthroughMoveAfterDelete && expectedSourceObjectId is not null
                            ? await passthroughMoveAfterDelete.MoveAsync(source.Path, newPath, expectedSourceObjectId, ct).ConfigureAwait(false)
                            : await _vault.MoveAsync(source.Path, newPath, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    moved = _vault is PassthroughDriveBackend passthroughMove && expectedSourceObjectId is not null
                        ? await passthroughMove.MoveAsync(source.Path, newPath, expectedSourceObjectId, ct).ConfigureAwait(false)
                        : await _vault.MoveAsync(source.Path, newPath, ct).ConfigureAwait(false);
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
                        movedEntry = await _vault.CurrentFileAsync(newPath, ct).ConfigureAwait(false);
                    }
                }

                lock (_activeWritesLock)
                {
                    if (info.Context is FileHandle movedHandle)
                    {
                        if (movedHandle.WriteSession is { } ws &&
                            _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(oldPath, ws)))
                        {
                            ws.UpdatePath(newPath);
                            _activeWrites[newPath] = ws;
                        }
                        movedHandle.UpdatePath(newPath);
                    }

                    if (!source.IsDirectory)
                    {
                        foreach (var open in _openHandles.Values)
                        {
                            if (ReferenceEquals(open, info.Context)) continue;
                            var openOldPath = open.VaultPath;
                            if (!SamePeerFile(openOldPath, open.ExpectedEntry, source.Path, source)) continue;
                            if (open.WriteSession is { } ws && _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(openOldPath, ws)))
                            {
                                ws.UpdatePath(newPath);
                                _activeWrites[newPath] = ws;
                            }
                            open.UpdatePath(newPath);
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
                        var dirComparison = ParentHasCaseCollision(SplitParent(oldDir).Parent)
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
                            if (open.WriteSession is { } ws && _activeWrites.TryRemove(new KeyValuePair<string, WriteSession>(openOldPath, ws)))
                            {
                                ws.UpdatePath(openNewPath);
                                _activeWrites[openNewPath] = ws;
                            }
                            open.UpdatePath(openNewPath);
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

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info) => DokanResult.Success;

    public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime, DateTime? lastWriteTime, IDokanFileInfo info)
    {
        if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
            return DokanResult.Unsuccessful;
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
                candidate = FindPeerActiveWriteLocked(handle.VaultPath, handle.ExpectedEntry) ?? handle.WriteSession;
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
                if (IsBlockedByMoveInFlightLocked(path))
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
        foreach (var handle in handles)
        {
            if (handle.WriteSession is { } session)
            {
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
        await _pendingFlushGate.WaitAsync().ConfigureAwait(false);
        try
        {
            PendingSave[] leftover;
            List<PendingSave>? toZero = null;
            List<(string VaultPath, Exception Error)>? toNotify = null;
            lock (_pendingSavesLock)
            {
                leftover = _pendingSaves.ToArray();
                _pendingSaves.Clear();
                _pendingSaveBytes = 0;
                foreach (var item in leftover)
                {
                    item.Removed = true;
                    if (!item.FailureNotified)
                    {
                        item.FailureNotified = true;
                        (toNotify ??= []).Add((item.VaultPath, item.LastError ?? new IOException(Loc.T("Google ドライブへのアップロードに失敗しました"))));
                    }
                    if (!item.Sending)
                        (toZero ??= []).Add(item);
                }
            }
            if (toNotify is not null)
            {
                foreach (var (path, err) in toNotify)
                    RecordSaveFailureAndNotify(path, err);
            }
            if (toZero is not null)
            {
                foreach (var item in toZero)
                    item.ZeroPlaintext();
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
        private readonly object _sessionLock = new();
        private RefCountedReadHandle? _readHandle;
        private string _vaultPath;
        private bool _existedInVault;
        private VaultEntry? _expectedEntry;
        private long _fileSize;
        private DateTime _modifiedUtc;
        private DateTime? _pendingTimestampSyncUtc;
        private bool _emptyHeaderAuthenticated;
        private int _cleanedUp;
        private int _disposed;

        public FileHandle(long id, IVaultBackend vault, string vaultPath, bool isDirectory, long fileSize, DateTime modifiedUtc, bool existedInVault, CancellationToken providerStop, VaultEntry? expectedEntry, WriteSession? writeSession, bool hasDataOrDeleteAccess = false)
        {
            _ = providerStop;
            Id = id;
            _vault = vault;
            _vaultPath = vaultPath;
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

        public void UpdatePath(string newPath)
        {
            lock (_handleLock) _vaultPath = newPath;
            WriteSession?.UpdatePath(newPath);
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
                _emptyHeaderAuthenticated = false;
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
                _emptyHeaderAuthenticated = false;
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
            lock (_sessionLock)
            {
                if (WriteSession is { } created) return created;
                bool existed;
                long size;
                VaultEntry? expected;
                DateTime? pendingUtc;
                lock (_handleLock)
                {
                    existed = _existedInVault;
                    size = _fileSize;
                    expected = _expectedEntry;
                    pendingUtc = _pendingTimestampSyncUtc;
                }
                var session = new WriteSession(_vault, VaultPath, existed, size, dirty: false, expected, streaming, stop);
                if (pendingUtc is { } ts) session.SetLastWriteUtc(ts);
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

            bool existed;
            bool emptyHeaderAuthenticated;
            long fileSize;
            lock (_handleLock)
            {
                existed = _existedInVault;
                emptyHeaderAuthenticated = _emptyHeaderAuthenticated;
                fileSize = _fileSize;
            }

            if (fileSize == 0 && offset == 0 && existed && !emptyHeaderAuthenticated)
            {
                var emptyLease = await AcquireReadHandleAsync(ct).ConfigureAwait(false);
                if (emptyLease is null)
                    return (DokanResult.Unsuccessful, 0);
                try
                {
                    var n = await emptyLease.Handle.ReadAsync(0, destination.AsMemory(0, Math.Min(1, destination.Length)), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        lock (_handleLock) _emptyHeaderAuthenticated = true;
                    }
                    return (DokanResult.Success, n);
                }
                finally
                {
                    emptyLease.Release();
                }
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
            if (Volatile.Read(ref _disposed) != 0) return;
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
            RefCountedReadHandle? detached;
            lock (_handleLock)
            {
                detached = _readHandle;
                _readHandle = null;
            }
            detached?.Release();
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

        private bool _existedInVault;
        private long _existingSize;
        private string _vaultPath;
        private VaultEntry? _expectedEntry;
        private VaultEntry? _lastCommittedEntry;
        private byte[]? _lastCommittedSha256;
        private MemoryStream? _ram;
        private long _ramLength;
        private long _ramWrittenEnd;
        private Pipe? _pipe;
        private CancellationTokenSource? _uploadCts;
        private Task? _uploadTask;
        private long _streamedBytes;
        private long _highestWrittenEnd;
        private int _reorderBufferedBytes;
        private long? _declaredEndOfFile;
        private long? _preallocatedHint;
        private DateTime _lastWriteUtc;
        private DateTime? _committedModifiedUtc;
        private bool _explicitLastWriteUtc;
        private bool _preloaded;
        private bool _dirty;
        private bool _faulted;
        private int _hasCommittedOnHandle;
        private int _committedOrAborted;
        private int _aborted;
        private int _disposed;

        public WriteSession(IVaultBackend vault, string vaultPath, bool existedInVault, long existingSize, bool dirty, VaultEntry? expectedEntry, StreamingControl streaming, CancellationToken providerStop)
        {
            _vault = vault;
            _vaultPath = vaultPath;
            _existedInVault = existedInVault;
            _existingSize = existingSize;
            _expectedEntry = expectedEntry;
            _streaming = streaming;
            _providerStop = providerStop;
            _dirty = dirty;
            _preloaded = dirty || !existedInVault;
            _ram = new MemoryStream();
            _committedModifiedUtc = !dirty ? expectedEntry?.ModifiedUtc.UtcDateTime : null;
            _lastWriteUtc = !dirty && expectedEntry is not null ? expectedEntry.ModifiedUtc.UtcDateTime : DateTime.UtcNow;
        }

        public bool ExistedInVault { get { lock (_stateLock) return _existedInVault; } }
        public VaultEntry? ExpectedEntry { get { lock (_stateLock) return _expectedEntry; } }
        public bool HasRetainedRam { get { lock (_stateLock) return _pipe is null && _ram is not null && _preloaded; } }
        public bool HasCommittedOnHandle => Volatile.Read(ref _hasCommittedOnHandle) != 0;
        public bool HasPreSizedReservation { get { lock (_stateLock) return _declaredEndOfFile is not null || _preallocatedHint is not null; } }
        public bool HasIncompletePreSizedRam()
        {
            lock (_stateLock)
                return _pipe is null && _declaredEndOfFile is { } d && (_ram is null || _ram.Length < d || _ramWrittenEnd < d);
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
        public bool TryDetachRamForRescue(out byte[]? plaintext, out byte[]? sha256, out VaultEntry? expectedEntry, out DateTime? modifiedUtc)
        {
            plaintext = null;
            sha256 = null;
            expectedEntry = null;
            modifiedUtc = null;
            MemoryStream? ramToDispose;
            lock (_stateLock)
            {
                if (_pipe is not null
                    || Volatile.Read(ref _faulted)
                    || !Volatile.Read(ref _dirty)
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
                modifiedUtc = _explicitLastWriteUtc ? _lastWriteUtc : null;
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
            _ramWrittenEnd = _ramWrittenRanges.Count > 0 && _ramWrittenRanges[0].Start == 0 ? _ramWrittenRanges[0].End : 0;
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
            _ramWrittenEnd = _ramWrittenRanges.Count > 0 && _ramWrittenRanges[0].Start == 0 ? _ramWrittenRanges[0].End : 0;
        }
        private void ResetRamWrittenRangesLocked(long contiguousEnd)
        {
            _ramWrittenRanges.Clear();
            if (contiguousEnd > 0)
                _ramWrittenRanges.Add((0, contiguousEnd));
            _ramWrittenEnd = contiguousEnd;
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
                return _pipe is not null && _declaredEndOfFile is { } exp && Volatile.Read(ref _streamedBytes) < exp;
        }
        public bool HasReachedDeclaredStreamEnd()
        {
            lock (_stateLock)
                return _pipe is not null && _reorderBuffer.Count == 0 && _declaredEndOfFile is { } exp && exp > 0 && Volatile.Read(ref _streamedBytes) == exp;
        }
        public string CurrentVaultPath
        {
            get { lock (_stateLock) return _vaultPath; }
        }
        public bool IsStreaming
        {
            get { lock (_stateLock) return _pipe is not null; }
        }
        public bool IsDirty => Volatile.Read(ref _dirty);
        public bool IsFaulted => Volatile.Read(ref _faulted);
        public bool HasExplicitLastWriteUtc
        {
            get { lock (_stateLock) return _explicitLastWriteUtc; }
        }
        public DateTime? CommittedModifiedUtc
        {
            get { lock (_stateLock) return _committedModifiedUtc; }
        }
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
                    if (!Volatile.Read(ref _dirty) && _pipe is null)
                        return _explicitLastWriteUtc ? _lastWriteUtc : (_committedModifiedUtc ?? _lastWriteUtc);
                    return _lastWriteUtc;
                }
            }
        }
        private DateTime? ExplicitLastWriteUtc
        {
            get { lock (_stateLock) return _explicitLastWriteUtc ? _lastWriteUtc : null; }
        }

        public long CurrentLength
        {
            get
            {
                lock (_stateLock)
                {
                    var written = _pipe is not null
                        ? Math.Max(Volatile.Read(ref _streamedBytes), Volatile.Read(ref _highestWrittenEnd))
                        : Volatile.Read(ref _ramLength);
                    if (!_preloaded && _existingSize > written) written = _existingSize;
                    return _declaredEndOfFile is { } declared && declared > written ? declared : written;
                }
            }
        }

        public void UpdatePath(string newVaultPath)
        {
            lock (_stateLock) _vaultPath = newVaultPath;
        }

        public void UpdateExpectedEntry(VaultEntry? expectedEntry)
        {
            lock (_stateLock) _expectedEntry = expectedEntry;
        }

        public void MarkDirtyForCreateIfClean()
        {
            Volatile.Write(ref _dirty, true);
            Volatile.Write(ref _committedOrAborted, 0);
        }

        public void RestoreCleanAfterFailedCommit()
        {
            Volatile.Write(ref _dirty, false);
        }

        public (DateTime LastWriteUtc, bool ExplicitLastWriteUtc) CaptureLastWriteState()
        {
            lock (_stateLock) return (_lastWriteUtc, _explicitLastWriteUtc);
        }

        public void RestoreLastWriteState(DateTime lastWriteUtc, bool explicitLastWriteUtc)
        {
            lock (_stateLock)
            {
                if (!Volatile.Read(ref _dirty) && _pipe is null)
                {
                    _lastWriteUtc = lastWriteUtc;
                    _explicitLastWriteUtc = explicitLastWriteUtc;
                }
            }
        }

        public void SyncCommittedMetadata(VaultEntry entry)
        {
            lock (_stateLock)
            {
                _existedInVault = true;
                _existingSize = entry.PlaintextSize;
                _expectedEntry = entry;
                _committedModifiedUtc = entry.ModifiedUtc.UtcDateTime;
                if (!Volatile.Read(ref _dirty))
                {
                    _explicitLastWriteUtc = false;
                    _lastWriteUtc = entry.ModifiedUtc.UtcDateTime;
                }
                else if (!_explicitLastWriteUtc)
                {
                    _lastWriteUtc = entry.ModifiedUtc.UtcDateTime;
                }
            }
        }

        public void RecordCommitted(VaultEntry entry)
        {
            Volatile.Write(ref _hasCommittedOnHandle, 1);
            SyncCommittedMetadata(entry);
        }

        public void RecordCommittedFallback(long committedSize)
        {
            Volatile.Write(ref _hasCommittedOnHandle, 1);
            lock (_stateLock)
            {
                _existedInVault = true;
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
                _explicitLastWriteUtc = true;
            }
        }

        private void TouchLastWriteUtc()
        {
            lock (_stateLock)
            {
                if (!_explicitLastWriteUtc) _lastWriteUtc = DateTime.UtcNow;
            }
        }

        private void Poison()
        {
            Volatile.Write(ref _faulted, true);
            Abort();
        }

        public async Task<NtStatus> SetAllocationSizeAsync(long length, CancellationToken ct, bool gateAlreadyHeld = false)
        {
            if (Volatile.Read(ref _disposed) != 0) return DokanResult.Unsuccessful;
            if (!gateAlreadyHeld)
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _faulted)) return DokanResult.NotImplemented;

                if (_pipe is not null)
                {
                    var highWater = Math.Max(Volatile.Read(ref _streamedBytes), Volatile.Read(ref _highestWrittenEnd));
                    if (length < highWater)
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
                if (_streamedBytes == 0 && _ramLength == 0 && CurrentLength == 0)
                {
                    lock (_stateLock)
                        _preallocatedHint = length > RamBufferThreshold ? length : null;
                }

                if (length < CurrentLength)
                {
                    if (!_preloaded)
                    {
                        if (length == 0)
                        {
                            SetMemoryStreamLengthZeroingTail(_ram ??= new MemoryStream(), 0);
                            _preloaded = true;
                            Volatile.Write(ref _ramLength, 0);
                            lock (_stateLock)
                            {
                                ResetRamWrittenRangesLocked(0);
                                _declaredEndOfFile = null;
                                _preallocatedHint = null;
                            }
                            Volatile.Write(ref _dirty, true);
                            Volatile.Write(ref _committedOrAborted, 0);
                            TouchLastWriteUtc();
                            return DokanResult.Success;
                        }
                        var preload = await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false);
                        if (preload != DokanResult.Success)
                        {
                            if (Volatile.Read(ref _dirty)) Poison();
                            return preload;
                        }
                    }

                    if (length <= RamBufferThreshold)
                    {
                        if (_ram is not null)
                        {
                            SetMemoryStreamLengthZeroingTail(_ram, length);
                            Volatile.Write(ref _ramLength, length);
                            lock (_stateLock)
                            {
                                ClipRamWrittenRangesLocked(length);
                                _declaredEndOfFile = length > 0 && _ramWrittenEnd < length ? length : null;
                                _preallocatedHint = null;
                            }
                            Volatile.Write(ref _dirty, true);
                            Volatile.Write(ref _committedOrAborted, 0);
                            TouchLastWriteUtc();
                        }
                    }
                    else
                    {
                        lock (_stateLock)
                        {
                            _declaredEndOfFile = length;
                            _preallocatedHint = length;
                        }
                        Volatile.Write(ref _dirty, true);
                        Volatile.Write(ref _committedOrAborted, 0);
                        TouchLastWriteUtc();
                    }
                }
                return DokanResult.Success;
            }
            finally
            {
                if (!gateAlreadyHeld)
                    _gate.Release();
            }
        }

        public async Task<(bool Handled, NtStatus Status, int BytesRead)> ReadAsync(long offset, byte[] destination, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_pipe is not null)
                    return (true, DokanResult.NotImplemented, 0);
                if (!_preloaded && !Volatile.Read(ref _dirty))
                    return (false, DokanResult.Success, 0);
                if (_ram is null)
                    return (true, DokanResult.NotImplemented, 0);
                if (offset >= _ram.Length)
                    return (true, DokanResult.Success, 0);
                _ram.Position = offset;
                var read = _ram.Read(destination, 0, destination.Length);
                return (true, DokanResult.Success, read);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<NtStatus> SetEndOfFileAsync(long length, CancellationToken ct, bool gateAlreadyHeld = false)
        {
            if (!gateAlreadyHeld)
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _faulted)) return DokanResult.NotImplemented;

                if (_pipe is not null)
                {
                    var highWater = Math.Max(Volatile.Read(ref _streamedBytes), Volatile.Read(ref _highestWrittenEnd));
                    if (length < highWater)
                    {
                        Poison();
                        return DokanResult.NotImplemented;
                    }
                    long? existingDeclared;
                    lock (_stateLock) existingDeclared = _declaredEndOfFile;
                    if (length > highWater && (existingDeclared is null || length > existingDeclared.Value))
                        return DokanResult.NotImplemented;
                    lock (_stateLock) _declaredEndOfFile = length;
                    TouchLastWriteUtc();
                    return DokanResult.Success;
                }

                if (!Volatile.Read(ref _dirty) && length == CurrentLength)
                {
                    if (length <= RamBufferThreshold)
                        lock (_stateLock) _preallocatedHint = null;
                    return DokanResult.Success;
                }

                if (!_preloaded)
                {
                    if (length == 0)
                    {
                        SetMemoryStreamLengthZeroingTail(_ram ??= new MemoryStream(), 0);
                        _preloaded = true;
                        Volatile.Write(ref _ramLength, 0);
                        lock (_stateLock)
                        {
                            ResetRamWrittenRangesLocked(0);
                            _preallocatedHint = null;
                        }
                    }
                    else
                    {
                        var preload = await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false);
                        if (preload != DokanResult.Success)
                        {
                            if (Volatile.Read(ref _dirty)) Poison();
                            return preload;
                        }
                    }
                }

                long ramWrittenEndBeforeEof;
                lock (_stateLock) ramWrittenEndBeforeEof = _ramWrittenEnd;
                if (length > RamBufferThreshold && (_ram is { Length: > 0 } || ramWrittenEndBeforeEof > 0))
                    return DokanResult.NotImplemented;

                Volatile.Write(ref _dirty, true);
                Volatile.Write(ref _committedOrAborted, 0);
                TouchLastWriteUtc();
                if (length <= RamBufferThreshold)
                {
                    _ram = EnsureRamCapacityZeroingOld(_ram!, length);
                    SetMemoryStreamLengthZeroingTail(_ram, length);
                    Volatile.Write(ref _ramLength, length);
                    lock (_stateLock)
                    {
                        ClipRamWrittenRangesLocked(length);
                        _declaredEndOfFile = length > 0 && _ramWrittenEnd < length ? length : null;
                        _preallocatedHint = null;
                    }
                }
                else
                {
                    // Record large pre-sized EOF (> 16 MiB CopyFileEx / Explorer copy) without pre-allocating RAM.
                    lock (_stateLock) _declaredEndOfFile = length;
                }
                return DokanResult.Success;
            }
            finally
            {
                if (!gateAlreadyHeld)
                    _gate.Release();
            }
        }

        public async Task<(NtStatus Status, int BytesWritten, bool ReadyForEagerCommit)> WriteAsync(long offset, ReadOnlyMemory<byte> data, bool isPagingIo, CancellationToken ct, bool gateAlreadyHeld = false)
        {
            if (!gateAlreadyHeld)
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _faulted)) return (DokanResult.NotImplemented, 0, false);

                if (_pipe is null)
                {
                    if (!_preloaded)
                    {
                        var preload = await PreloadExistingUnlockedAsync(ct).ConfigureAwait(false);
                        if (preload != DokanResult.Success)
                        {
                            if (Volatile.Read(ref _dirty)) Poison();
                            return (preload, 0, false);
                        }
                    }

                    long? declaredEof;
                    long? preallocHint;
                    lock (_stateLock)
                    {
                        declaredEof = _declaredEndOfFile;
                        preallocHint = _preallocatedHint;
                    }

                    var ramLen = _ram!.Length;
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
                        _ram = EnsureRamCapacityZeroingOld(_ram, endOffset);
                        _ram.Position = targetOffset;
                        _ram.Write(data.Span);
                        Volatile.Write(ref _ramLength, _ram.Length);
                        long ramWrittenEnd;
                        lock (_stateLock)
                        {
                            if (data.Length > 0)
                                RecordRamWrittenRangeLocked(targetOffset, endOffset);
                            ramWrittenEnd = _ramWrittenEnd;
                        }
                        Volatile.Write(ref _dirty, true);
                        Volatile.Write(ref _committedOrAborted, 0);
                        TouchLastWriteUtc();
                        var readyRam = !isPagingIo
                            && declaredEof is { } exactRam && exactRam > 0
                            && ramWrittenEnd == exactRam
                            && _ram.Length == exactRam;
                        return (DokanResult.Success, data.Length, readyRam);
                    }

                    // Exceeds 16 MiB RAM threshold (or pre-sized > 16 MiB copy): transition to bounded Pipe streaming.
                    if (!startStreamingEarly && targetOffset != ramLen)
                    {
                        if (Volatile.Read(ref _dirty)) Poison();
                        return (DokanResult.NotImplemented, 0, false);
                    }

                    await TransitionToPipeUnlockedAsync(ct).ConfigureAwait(false);
                }

                if (_uploadTask is { IsCompleted: true } completed)
                {
                    await completed.ConfigureAwait(false);
                }

                long? streamDeclaredEof;
                lock (_stateLock) streamDeclaredEof = _declaredEndOfFile;
                var currentHighWater = Math.Max(Volatile.Read(ref _streamedBytes), Volatile.Read(ref _highestWrittenEnd));
                var streamOffset = offset < 0
                    ? (streamDeclaredEof is { } sd && sd > currentHighWater ? sd : currentHighWater)
                    : offset;
                if (streamOffset < _streamedBytes)
                {
                    Poison();
                    return (DokanResult.NotImplemented, 0, false);
                }

                if (data.Length == 0)
                {
                    Volatile.Write(ref _dirty, true);
                    TouchLastWriteUtc();
                    return (DokanResult.Success, 0, false);
                }

                if (streamOffset > _streamedBytes)
                {
                    var chunkEnd = streamOffset + data.Length;
                    lock (_stateLock)
                    {
                        if (_reorderBuffer.Count >= MaxReorderChunks
                            || chunkEnd - _streamedBytes > MaxReorderBytes
                            || _reorderBufferedBytes + data.Length > MaxReorderBytes
                            || OverlapsReorderBufferLocked(streamOffset, chunkEnd))
                        {
                            Poison();
                            return (DokanResult.NotImplemented, 0, false);
                        }

                        var copy = data.ToArray();
                        _reorderBuffer[streamOffset] = copy;
                        _reorderBufferedBytes += copy.Length;
                    }
                    if (chunkEnd > Volatile.Read(ref _highestWrittenEnd))
                        Volatile.Write(ref _highestWrittenEnd, chunkEnd);
                    Volatile.Write(ref _dirty, true);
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
                        if (!_reorderBuffer.TryGetValue(_streamedBytes, out nextChunk))
                            break;
                        _reorderBuffer.Remove(_streamedBytes);
                        _reorderBufferedBytes -= nextChunk.Length;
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

                Volatile.Write(ref _dirty, true);
                TouchLastWriteUtc();
                var readyStream = !isPagingIo
                    && streamDeclaredEof is { } exactStream && exactStream > 0
                    && Volatile.Read(ref _streamedBytes) == exactStream
                    && !HasPendingReorderChunks();
                return (DokanResult.Success, data.Length, readyStream);
            }
            catch
            {
                if (_pipe is not null) Poison();
                throw;
            }
            finally
            {
                if (!gateAlreadyHeld)
                    _gate.Release();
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
                _reorderBufferedBytes = 0;
            }
        }

        private async Task WriteToPipeUnlockedAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            _streaming.BeginPusher();
            try
            {
                var flush = await _pipe!.Writer.WriteAsync(bytes, ct).ConfigureAwait(false);
                if (flush.IsCompleted)
                {
                    if (_uploadTask is not null) await _uploadTask.ConfigureAwait(false);
                    throw new IOException("Upload stream ended unexpectedly.");
                }
                _streaming.TouchActivity();
                var next = _streamedBytes + bytes.Length;
                Volatile.Write(ref _streamedBytes, next);
                if (next > Volatile.Read(ref _highestWrittenEnd))
                    Volatile.Write(ref _highestWrittenEnd, next);
            }
            finally
            {
                _streaming.EndPusher();
            }
        }

        private async Task<NtStatus> PreloadExistingUnlockedAsync(CancellationToken ct)
        {
            if (_preloaded) return DokanResult.Success;
            bool existed;
            long existingSize;
            string path;
            string? expectedRevision;
            lock (_stateLock)
            {
                existed = _existedInVault;
                existingSize = _existingSize;
                path = _vaultPath;
                expectedRevision = _expectedEntry?.Revision;
            }
            if (existingSize > RamBufferThreshold)
                return DokanResult.NotImplemented;
            _ram ??= new MemoryStream();
            if (existed)
            {
                SetMemoryStreamLengthZeroingTail(_ram, 0);
                if (existingSize > 0)
                    _ram = EnsureRamCapacityZeroingOld(_ram, existingSize);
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
                            _ram.Write(buf, 0, n);
                            offset += n;
                        }
                    }
                }
                catch (Exception ex) when (ex is StorageFileChangedException or StorageConflictException)
                {
                    SetMemoryStreamLengthZeroingTail(_ram, 0);
                    return DokanResult.SharingViolation;
                }
                catch
                {
                    SetMemoryStreamLengthZeroingTail(_ram, 0);
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(buf);
                    ArrayPool<byte>.Shared.Return(buf);
                }
                Volatile.Write(ref _ramLength, _ram.Length);
                lock (_stateLock) ResetRamWrittenRangesLocked(_ram.Length);
            }
            else
            {
                lock (_stateLock) ResetRamWrittenRangesLocked(0);
            }
            _preloaded = true;
            return DokanResult.Success;
        }

        private async Task TransitionToPipeUnlockedAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _aborted) != 0)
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
                        if (Volatile.Read(ref _dirty)) Poison();
                        throw new StreamingSlotsExhaustedException();
                    }
                }
            }
            _streaming.TouchActivity();
            var slotHandedToUpload = false;
            try
            {
                if (Volatile.Read(ref _aborted) != 0)
                    throw new OperationCanceledException("Write aborted.");

                string vaultPath;
                bool existedInVault;
                VaultEntry? expectedEntry;
                DateTime? modifiedUtc;
                lock (_stateLock)
                {
                    vaultPath = _vaultPath;
                    existedInVault = _existedInVault;
                    expectedEntry = _expectedEntry;
                    modifiedUtc = _explicitLastWriteUtc ? _lastWriteUtc : null;
                }
                if (existedInVault && expectedEntry is null)
                {
                    expectedEntry = await RecoverExistingEntryAsync(vaultPath, ct).ConfigureAwait(false)
                        ?? throw new StorageFileChangedException(vaultPath);
                    lock (_stateLock) _expectedEntry = expectedEntry;
                }

                var pipe = new Pipe(new PipeOptions(
                    pauseWriterThreshold: PipePauseThreshold,
                    resumeWriterThreshold: PipeResumeThreshold,
                    useSynchronizationContext: false));
                var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(_providerStop);
                var uploadToken = uploadCts.Token;
                lock (_stateLock)
                {
                    _pipe = pipe;
                    _uploadCts = uploadCts;
                }

                if (Volatile.Read(ref _aborted) != 0)
                {
                    try { uploadCts.Cancel(); } catch (ObjectDisposedException) { }
                    try { pipe.Writer.Complete(new OperationCanceledException("Write aborted.")); } catch (Exception) { }
                    try { pipe.Reader.Complete(new OperationCanceledException("Write aborted.")); } catch (Exception) { }
                    throw new OperationCanceledException("Write aborted.");
                }

                var readerStream = new ActivityTrackingReadStream(pipe.Reader.AsStream(), _streaming.TouchActivity);
                slotHandedToUpload = true;
                var uploadTask = Task.Run(async () =>
                {
                    try
                    {
                        var committedEntry = await _vault.PutVersionEntryAsync(vaultPath, readerStream, expectedEntry, modifiedUtc, uploadToken).ConfigureAwait(false);
                        lock (_stateLock) _lastCommittedEntry = committedEntry;
                        await pipe.Reader.CompleteAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await pipe.Reader.CompleteAsync(ex).ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        _streaming.TouchActivity();
                        try { _streaming.Slots.Release(); }
                        catch (ObjectDisposedException) { }
                    }
                }, CancellationToken.None);
                lock (_stateLock) _uploadTask = uploadTask;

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
                        if (ram.Length > 0)
                        {
                            _streaming.BeginPusher();
                            ram.Position = 0;
                            var chunk = new byte[PipeDrainChunkSize];
                            try
                            {
                                int read;
                                while ((read = ram.Read(chunk, 0, chunk.Length)) > 0)
                                {
                                    var flush = await pipe.Writer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
                                    if (flush.IsCompleted)
                                    {
                                        await uploadTask.ConfigureAwait(false);
                                        throw new IOException("Upload stream ended unexpectedly.");
                                    }
                                    _streaming.TouchActivity();
                                    var next = _streamedBytes + read;
                                    Volatile.Write(ref _streamedBytes, next);
                                    if (next > Volatile.Read(ref _highestWrittenEnd))
                                        Volatile.Write(ref _highestWrittenEnd, next);
                                }
                            }
                            finally
                            {
                                _streaming.EndPusher();
                                CryptographicOperations.ZeroMemory(chunk);
                            }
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

        public async Task<NtStatus> FlushAsync(CancellationToken ct, bool gateAlreadyHeld = false)
        {
            if (!gateAlreadyHeld)
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _faulted)) return DokanResult.NotImplemented;
                if (_uploadTask is { IsCompleted: true } completed)
                    await completed.ConfigureAwait(false);
                if (HasPendingReorderChunks())
                    return DokanResult.Success;
                if (_pipe is not null)
                {
                    _streaming.BeginPusher();
                    try
                    {
                        var flush = await _pipe.Writer.FlushAsync(ct).ConfigureAwait(false);
                        if (flush.IsCompleted && _uploadTask is not null)
                            await _uploadTask.ConfigureAwait(false);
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
                if (_pipe is not null) Poison();
                throw;
            }
            finally
            {
                if (!gateAlreadyHeld)
                    _gate.Release();
            }
        }

        public async Task<bool> CommitAsync(CancellationToken ct, bool keepRamForFurtherWrites = false, bool gateAlreadyHeld = false, bool computeSha256 = false)
        {
            if (!gateAlreadyHeld)
                await _gate.WaitAsync(ct).ConfigureAwait(false);
            var pipeWasActive = false;
            try
            {
                if (Volatile.Read(ref _faulted))
                {
                    Abort();
                    return false;
                }
                if (!Volatile.Read(ref _dirty)) return false;
                if (Interlocked.Exchange(ref _committedOrAborted, 1) != 0) return false;
                lock (_stateLock) _lastCommittedSha256 = null;

                if (_pipe is null)
                {
                    long? declaredEof;
                    lock (_stateLock) declaredEof = _declaredEndOfFile;
                    var ram = _ram!;
                    // Never zero-fill multi-GB pre-sized files when source crashed or cancelled before writing data.
                    if (declaredEof is { } targetLen && targetLen > RamBufferThreshold && ram.Length < targetLen)
                    {
                        Poison();
                        throw new IOException("Incomplete pre-sized write stream.");
                    }

                    string vaultPath;
                    bool existedInVault;
                    VaultEntry? expectedEntry;
                    DateTime? modifiedUtc;
                    lock (_stateLock)
                    {
                        vaultPath = _vaultPath;
                        existedInVault = _existedInVault;
                        expectedEntry = _expectedEntry;
                        modifiedUtc = _explicitLastWriteUtc ? _lastWriteUtc : null;
                    }
                    if (existedInVault && expectedEntry is null)
                    {
                        expectedEntry = await RecoverExistingEntryAsync(vaultPath, ct).ConfigureAwait(false)
                            ?? throw new StorageFileChangedException(vaultPath);
                        lock (_stateLock) _expectedEntry = expectedEntry;
                    }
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
                    var committedEntry = await _vault.PutVersionEntryAsync(vaultPath, ram, expectedEntry, modifiedUtc, ct).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        _lastCommittedEntry = committedEntry;
                        _lastCommittedSha256 = sha256;
                    }
                    Volatile.Write(ref _dirty, false);
                    if (keepRamForFurtherWrites)
                    {
                        lock (_stateLock)
                        {
                            _declaredEndOfFile = null;
                            ResetRamWrittenRangesLocked(ram.Length);
                        }
                        Volatile.Write(ref _committedOrAborted, 0);
                    }
                    return true;
                }

                pipeWasActive = true;
                _streaming.BeginPusher();
                try
                {
                    if (HasPendingReorderChunks())
                    {
                        ClearReorderBuffer();
                        Poison();
                        Task? abortedUpload;
                        lock (_stateLock) abortedUpload = _uploadTask;
                        if (abortedUpload is not null)
                        {
                            try { await abortedUpload.ConfigureAwait(false); }
                            catch (Exception) { }
                        }
                        throw new IOException("Incomplete non-contiguous write stream.");
                    }

                    // Abort instead of zero-padding if source crashed or cancelled before reaching declared EOF.
                    long? pipeDeclaredEof;
                    lock (_stateLock) pipeDeclaredEof = _declaredEndOfFile;
                    if (pipeDeclaredEof is { } expectedLen && Volatile.Read(ref _streamedBytes) < expectedLen)
                    {
                        Poison();
                        Task? abortedUpload;
                        lock (_stateLock) abortedUpload = _uploadTask;
                        if (abortedUpload is not null)
                        {
                            try { await abortedUpload.ConfigureAwait(false); }
                            catch (Exception) { }
                        }
                        throw new IOException("Incomplete pre-sized write stream.");
                    }

                    await _pipe!.Writer.CompleteAsync().ConfigureAwait(false);
                    if (_uploadTask is not null)
                        await _uploadTask.ConfigureAwait(false);
                }
                finally
                {
                    _streaming.EndPusher();
                }
                var committedLen = Volatile.Read(ref _streamedBytes);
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
                    _existedInVault = true;
                    _existingSize = committedLen;
                    _preloaded = false;
                    staleRam = _ram;
                    _ram = null;
                    Volatile.Write(ref _ramLength, 0);
                    ResetRamWrittenRangesLocked(0);
                    Volatile.Write(ref _streamedBytes, 0);
                    Volatile.Write(ref _highestWrittenEnd, 0);
                }
                ZeroAndDisposeMemoryStream(staleRam);
                doneCts?.Dispose();
                Volatile.Write(ref _hasCommittedOnHandle, 1);
                Volatile.Write(ref _dirty, false);
                Volatile.Write(ref _committedOrAborted, 0);
                return true;
            }
            catch
            {
                if (pipeWasActive || _pipe is not null)
                {
                    Poison();
                }
                else if (!Volatile.Read(ref _faulted))
                {
                    // Transient RAM commit failure: keep _dirty == true and allow subsequent FlushFileBuffers / Cleanup retry.
                    Volatile.Write(ref _committedOrAborted, 0);
                }
                throw;
            }
            finally
            {
                if (!gateAlreadyHeld)
                    _gate.Release();
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0) return;
            Volatile.Write(ref _committedOrAborted, 1);
            ClearReorderBuffer();
            try { _abortCts.Cancel(); }
            catch (ObjectDisposedException) { }
            CancellationTokenSource? cts;
            Pipe? pipe;
            lock (_stateLock)
            {
                cts = _uploadCts;
                pipe = _pipe;
            }
            try { cts?.Cancel(); }
            catch (ObjectDisposedException) { }
            try { pipe?.Writer.Complete(new OperationCanceledException("Write aborted.")); }
            catch (Exception) { }
            try { pipe?.Reader.Complete(new OperationCanceledException("Write aborted.")); }
            catch (Exception) { }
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Abort();
            ClearReorderBuffer();
            Task? task;
            MemoryStream? ram;
            lock (_stateLock)
            {
                task = _uploadTask;
                ram = _ram;
                _ram = null;
                Volatile.Write(ref _ramLength, 0);
            }
            if (task is { IsCompleted: false })
            {
                try { task.GetAwaiter().GetResult(); }
                catch (Exception) { }
            }
            ZeroAndDisposeMemoryStream(ram);
            _uploadCts?.Dispose();
            _uploadCts = null;
            _abortCts.Dispose();
            // Do not dispose _gate (SemaphoreSlim without AvailableWaitHandle holds zero unmanaged OS handles);
            // avoids ObjectDisposedException if a late concurrent caller enters/exits around disposal.
        }
    }
}
