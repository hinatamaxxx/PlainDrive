using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>Where CryptDrive's durable full-license status comes from.</summary>
public enum LicenseSource
{
    /// <summary>Not the Store's package (a local source build per LICENSE.txt Clause 2, or unit tests): licensed.</summary>
    NotStore,
    /// <summary><c>CRYPTDRIVE_LICENSE_MODE</c> set (unlicensed/free or licensed/full) on a non-Store build.</summary>
    Override,
    /// <summary>Verified by the Microsoft Store (Windows' license cache, the user's collection, or a purchase just confirmed).</summary>
    Store,
    /// <summary>Store license not yet read or unavailable in a Store package: fail-closed (unlicensed until verified).</summary>
    StoreUnavailable,
    /// <summary>Simulated purchase in a non-Store test run (<see cref="StoreLicense.SimulatePurchase"/>).</summary>
    Simulated
}

/// <summary>Whether the durable full-license add-on is owned, and where that answer came from.</summary>
public sealed record LicenseState(bool IsLicensed, LicenseSource Source)
{
    public static readonly LicenseState Full = new(true, LicenseSource.NotStore);
    public static readonly LicenseState Unlicensed = new(false, LicenseSource.StoreUnavailable);
}

/// <summary>Outcome of a Microsoft Store durable add-on purchase request.</summary>
public enum PurchaseOutcome { Purchased, AlreadyPurchased, NotPurchased, NetworkError, ServerError, NotAvailable }

/// <summary>
/// CryptDrive's durable full-license check against the Microsoft Store (Free Main App + Durable Add-on model).
/// <para>
/// When running as the Microsoft Store package (<see cref="MsixPackage.HasStoreIdentity"/>), the initial state before
/// <c>StoreContext.GetAppLicenseAsync()</c> completes is fail-closed (<c>IsLicensed == false</c>), and errors/offline
/// failures without a prior verified Store answer stay <c>IsLicensed == false</c> (Windows itself supplies the signed
/// offline Store license cache to <c>GetAppLicenseAsync</c> for genuine buyers). Ownership is verified by inspecting
/// <c>IStoreAppLicense.AddOnLicenses</c> for an active add-on matching <see cref="MsixPackage.FullLicenseAddOnProductId"/>
/// or <see cref="EffectiveAddOnStoreId"/>, and when that cache has none, by asking the Store for the user's collection.
/// </para>
/// <para>
/// Outside the Store package (local source builds and tests), CryptDrive defaults to licensed (<see cref="LicenseSource.NotStore"/>)
/// unless <c>CRYPTDRIVE_LICENSE_MODE=unlicensed</c> (or <c>free</c>) is set on a non-<c>STORE_BUILD</c> binary, in which
/// case <see cref="RequestPurchaseAsync"/> simulates purchase via <see cref="SimulatePurchase"/> so the full flow can be
/// tested locally.
/// </para>
/// </summary>
public static class StoreLicense
{
    public const string ModeVariable = AppBrand.LicenseModeEnvVar;
    public const string AddOnStoreIdVariable = AppBrand.AddonStoreIdEnvVar;

    private static readonly object Gate = new();
    /// <summary>
    /// Separate lock for creating the StoreContext (starts the Store broker, which can take moments), so reading
    /// <see cref="Current"/> from UI threads never blocks on it.
    /// </summary>
    private static readonly object ContextGate = new();
    private static LicenseState _state = Initial();
    /// <summary>
    /// Monotonic ticket counters so an older, slower Store read never overwrites a newer read's answer.
    /// </summary>
    private static long _readsStarted, _readApplied, _generation;
    /// <summary>
    /// The Store confirmed a purchase in this process and no read has seen it yet: until one does, "not owned" is only the
    /// license cache or the collection lagging, and does not take the license away.
    /// </summary>
    private static bool _purchaseConfirmedPendingSync;
    private static Task _initialOnlineCheck = Task.CompletedTask;
    private static TaskCompletionSource? _initialOnlineCheckSource;
    private static SynchronizationContext? _context;
    private static nint _storeContext;
    private static nint _licensesChanged;
    private static bool _initialized;

    /// <summary>
    /// Tracks the startup license check launched by <see cref="InitializeAsync"/> / <see cref="StartAsync"/> across both
    /// the local ClipSVC cache read and any follow-up background online check (already completed outside the Store package
    /// or once startup entitlement resolution finishes).
    /// </summary>
    internal static Task InitialOnlineCheck { get { lock (Gate) return _initialOnlineCheck; } }

    /// <summary>For unit tests: forces licensed (true) or unlicensed (false) in this async flow; null uses the process state.</summary>
    internal static readonly AsyncLocal<bool?> LicensedForTesting = new();

    /// <summary>The current license state.</summary>
    public static LicenseState Current
    {
        get
        {
            if (LicensedForTesting.Value is { } licensed) return new LicenseState(licensed, LicenseSource.Override);
            lock (Gate) return _state;
        }
    }

    /// <summary>Whether real vault operations (create, import, unlock, Explorer mount) are unlocked by the full license.</summary>
    public static bool IsLicensed => Current.IsLicensed;

    /// <summary>Raised on the UI thread (captured in <see cref="InitializeAsync"/>) when the license state changes.</summary>
    public static event Action? Changed;

    /// <summary>Parses <c>CRYPTDRIVE_LICENSE_MODE</c>: false for unlicensed/free, true for licensed/full/paid, null otherwise.</summary>
    internal static bool? ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "unlicensed" or "free" => false,
        "licensed" or "full" or "paid" or "purchased" => true,
        _ => null
    };

    /// <summary>Whether this process uses the Microsoft Store's license (has the Store's package identity).</summary>
    internal static bool FromStore => MsixPackage.HasStoreIdentity;

    /// <summary>Whether environment variable overrides are ignored (always for a Store package or STORE_BUILD binary).</summary>
    internal static bool IgnoresOverrides(bool fromStore, bool storeBuild) => fromStore || storeBuild;

    /// <summary>Parsed <see cref="ModeVariable"/> override, or null when ignored.</summary>
    internal static bool? ModeOverride(string? value, bool ignoresOverrides) => ignoresOverrides ? null : ParseMode(value);

    private static bool? ModeOverride() => ModeOverride(Environment.GetEnvironmentVariable(ModeVariable), IgnoresOverrides(FromStore, AppUpdater.IsStoreBuild));

    /// <summary>The effective 12-char Store ID for the durable full-license add-on (allows dev env override only when neither packaged with Store identity nor a STORE_BUILD).</summary>
    public static string EffectiveAddOnStoreId =>
        ResolveAddOnStoreId(MsixPackage.FullLicenseAddOnStoreId, Environment.GetEnvironmentVariable(AddOnStoreIdVariable), FromStore, AppUpdater.IsStoreBuild);

    internal static string ResolveAddOnStoreId(string configured, string? envOverride, bool fromStore, bool storeBuild)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        if (!IgnoresOverrides(fromStore, storeBuild) && !string.IsNullOrWhiteSpace(envOverride)) return envOverride.Trim();
        return "";
    }

    internal static LicenseState Initial(string? modeEnv, bool fromStore, bool storeBuild, bool hasStoreIdentity)
    {
        if (ModeOverride(modeEnv, IgnoresOverrides(fromStore, storeBuild)) is { } licensed)
            return new LicenseState(licensed, LicenseSource.Override);
        // Unpackaged execution of a STORE_BUILD binary must fail closed.
        if (storeBuild && !hasStoreIdentity)
            return LicenseState.Unlicensed;
        // Free-to-download Store package starts unlicensed until GetAppLicenseAsync confirms durable add-on ownership.
        return fromStore ? LicenseState.Unlicensed : LicenseState.Full;
    }

    private static LicenseState Initial() =>
        Initial(Environment.GetEnvironmentVariable(ModeVariable), FromStore, AppUpdater.IsStoreBuild, MsixPackage.HasStoreIdentity);

    /// <summary>
    /// Initializes Store license tracking (Store package only; no-op on local builds): subscribes to
    /// <c>OfflineLicensesChanged</c> and performs the initial <c>GetAppLicenseAsync</c> check (Windows' own cache, no network).
    /// Without a license there, the Store is asked in the background (<see cref="Changed"/> tells). Called once on the UI thread.
    /// </summary>
    public static async Task InitializeAsync()
    {
        TaskCompletionSource? startupCheck = null;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            _context = SynchronizationContext.Current;
            if (FromStore)
            {
                startupCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _initialOnlineCheckSource = startupCheck;
                _initialOnlineCheck = startupCheck.Task;
            }
        }
        if (!FromStore) return;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    var context = StoreContextInstance();
                    _licensesChanged = WinRtEventHandler.Create(Store.LicensesChangedHandler, () => _ = RefreshAsync());
                    WinRt.AddHandler(context, Store.ContextOfflineLicensesChangedAdd, _licensesChanged, "StoreContext.OfflineLicensesChanged");
                }
                catch (Exception error) when (error is COMException or InvalidCastException or TimeoutException)
                {
                    Console.Error.WriteLine($"Could not follow the Store's license: {error.Message}");
                }
            });
            await StartAsync(OwnedInLocalCache, OwnedInStore);
        }
        catch
        {
            startupCheck?.TrySetResult();
            throw;
        }
    }

    /// <summary>The startup check: waits for the local cache alone, then leaves the online check running when that has no license.</summary>
    internal static async Task StartAsync(Func<bool> ownedInLocalCache, Func<bool> ownedInStore)
    {
        long generation;
        TaskCompletionSource tcs;
        lock (Gate)
        {
            generation = _generation;
            if (_initialOnlineCheckSource is { Task.IsCompleted: false } existing)
            {
                tcs = existing;
            }
            else
            {
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _initialOnlineCheckSource = tcs;
                _initialOnlineCheck = tcs.Task;
            }
        }
        var handedOffOnline = false;
        try
        {
            await RefreshCoreAsync(ownedInLocalCache, ownedInStore, checkOnline: false);
            Task? onlineTask;
            lock (Gate)
            {
                if (generation != _generation || _state.IsLicensed) return;
                onlineTask = RefreshCoreAsync(ownedInLocalCache, ownedInStore, checkOnline: true);
                handedOffOnline = true;
            }
            _ = CompleteInitialCheckAsync(onlineTask, tcs);
        }
        finally
        {
            if (!handedOffOnline) tcs.TrySetResult();
        }
    }

    private static async Task CompleteInitialCheckAsync(Task onlineTask, TaskCompletionSource tcs)
    {
        try { await onlineTask; }
        catch (Exception error) { Console.Error.WriteLine($"Initial online Store license check failed: {error.Message}"); }
        finally { tcs.TrySetResult(); }
    }

    /// <summary>Re-reads the durable add-on license, from Windows' cache and then the Microsoft Store (Store package only).</summary>
    public static Task RefreshAsync() =>
        FromStore ? RefreshCoreAsync(OwnedInLocalCache, OwnedInStore, checkOnline: true) : Task.CompletedTask;

    internal static async Task RefreshCoreAsync(Func<bool> ownedInLocalCache, Func<bool> ownedInStore, bool checkOnline)
    {
        var ticket = Interlocked.Increment(ref _readsStarted);
        LicenseState? read;
        try { read = await Task.Run(() => Read(ownedInLocalCache, ownedInStore, checkOnline)); }
        catch (Exception error) when (IsStoreFailure(error))
        {
            // Keep existing state untouched on transient read failure (initial state is already Unlicensed,
            // and a previously verified Store answer is preserved without a race overwriting newer tickets).
            Console.Error.WriteLine($"Could not read the Store's license: {error.Message}");
            return;
        }
        if (read is not null) Set(read, ticket);
    }

    private static bool IsStoreFailure(Exception error) =>
        error is COMException or TimeoutException or InvalidCastException or OperationCanceledException;

    internal static bool IsNewer(long ticket, long applied) => ticket > applied;

    internal static bool Accepts(long ticket, long applied, bool answered, out long nowApplied)
    {
        nowApplied = applied;
        if (!IsNewer(ticket, applied)) return false;
        if (answered) nowApplied = ticket;
        return true;
    }

    /// <summary>
    /// License state after a Store read error: preserves an already-verified Store answer, otherwise stays fail-closed
    /// (<c>IsLicensed == false</c>) so network/Store errors never grant unpaid bypass.
    /// </summary>
    internal static LicenseState AfterFailedRead(LicenseState current) =>
        current.Source == LicenseSource.Store ? current : LicenseState.Unlicensed;

    /// <summary>Checks whether a Store add-on license entry represents an active full-license add-on.</summary>
    internal static bool MatchesAddOn(bool isActive, string? inAppOfferToken, string? skuStoreId, string expectedProductId, string expectedStoreId)
    {
        if (!isActive) return false;
        if (!string.IsNullOrEmpty(inAppOfferToken) && inAppOfferToken.Equals(expectedProductId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(expectedStoreId) && !string.IsNullOrEmpty(skuStoreId)
            && (skuStoreId.Equals(expectedStoreId, StringComparison.OrdinalIgnoreCase)
                || skuStoreId.StartsWith(expectedStoreId + "/", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    /// <summary>Applies a read's answer, or (<paramref name="ticket"/> null) a purchase the Store just confirmed, newer than every read so far.</summary>
    private static void Set(LicenseState state, long? ticket)
    {
        bool changed;
        SynchronizationContext? context;
        lock (Gate)
        {
            if (_state.Source == LicenseSource.Simulated) return;
            if (!Accepts(ticket ?? Interlocked.Increment(ref _readsStarted), _readApplied, answered: true, out var applied)) return;
            _readApplied = applied;
            if (_purchaseConfirmedPendingSync && state is { IsLicensed: false, Source: LicenseSource.Store }) return;
            _purchaseConfirmedPendingSync = ticket is null;
            changed = _state != state;
            _state = state;
            context = _context;
        }
        if (!changed) return;
        Console.WriteLine($"License: {(state.IsLicensed ? "full" : "unlicensed")} ({state.Source}).");
        RaiseChanged(context);
    }

    private static void RaiseChanged(SynchronizationContext? context)
    {
        if (context is not null) context.Post(_ => Changed?.Invoke(), null);
        else Changed?.Invoke();
    }

    /// <summary>
    /// Whether the full-license add-on is owned: first Windows' own license cache (<c>GetAppLicenseAsync</c>, works offline),
    /// then, when that has no add-on or fails with a Store error while <paramref name="checkOnline"/> is true, the Store itself.
    /// The cache of a PC the add-on was not bought on stays empty until Windows syncs it, so its "no" alone is not an answer
    /// (null without <paramref name="checkOnline"/>). Any failure without a confirmed "owned" throws: undetermined, and
    /// <see cref="RefreshCoreAsync"/> keeps the state there was.
    /// </summary>
    internal static LicenseState? Read(Func<bool> ownedInLocalCache, Func<bool> ownedInStore, bool checkOnline = true)
    {
        if (checkOnline) return new LicenseState(OwnedInEither(ownedInLocalCache, ownedInStore), LicenseSource.Store);
        return ownedInLocalCache() ? new LicenseState(true, LicenseSource.Store) : null;
    }

    private static bool OwnedInLocalCache()
    {
        var context = StoreContextInstance();
        var expectedStoreId = EffectiveAddOnStoreId;
        var operation = WinRt.CallForPointer(context, Store.ContextGetAppLicenseAsync, "StoreContext.GetAppLicenseAsync");
        var license = WinRt.WaitForPointer(operation, TimeSpan.FromSeconds(30), CancellationToken.None, "StoreContext.GetAppLicenseAsync");
        try
        {
            var addOns = WinRt.CallForPointer(license, Store.AppLicenseAddOnLicenses, "StoreAppLicense.AddOnLicenses");
            return AnyValue(addOns, Store.AddOnLicensesIterable, addOn => MatchesAddOn(
                WinRt.CallForBoolean(addOn, Store.StoreLicenseIsActive, "StoreLicense.IsActive"),
                WinRt.CallForString(addOn, Store.StoreLicenseInAppOfferToken, "StoreLicense.InAppOfferToken"),
                WinRt.CallForString(addOn, Store.StoreLicenseSkuStoreId, "StoreLicense.SkuStoreId"),
                MsixPackage.FullLicenseAddOnProductId, expectedStoreId));
        }
        finally { WinRt.Release(license); }
    }

    /// <summary>
    /// Asks the Store for the full-license add-on itself and its <c>IsInUserCollection</c> (the default SKU's), then for the
    /// add-ons the signed-in user has bought (being in that list is ownership).
    /// </summary>
    private static bool OwnedInStore()
    {
        var context = StoreContextInstance();
        var expectedStoreId = EffectiveAddOnStoreId;
        nint kinds = 0, ids = 0;
        try
        {
            kinds = WinRtStringIterable.Create("Durable");
            if (expectedStoreId.Length > 0) ids = WinRtStringIterable.Create(expectedStoreId);
            return OwnedInEither(
                () => expectedStoreId.Length > 0 && HasFullAddOn(
                    WinRt.CallForPointer(context, Store.ContextGetStoreProductsAsync, kinds, ids, "StoreContext.GetStoreProductsAsync"),
                    expectedStoreId, inUserCollection: false, "StoreContext.GetStoreProductsAsync"),
                () => HasFullAddOn(
                    WinRt.CallForPointer(context, Store.ContextGetUserCollectionAsync, kinds, "StoreContext.GetUserCollectionAsync"),
                    expectedStoreId, inUserCollection: true, "StoreContext.GetUserCollectionAsync"));
        }
        finally
        {
            WinRt.Release(ids);
            WinRt.Release(kinds);
        }
    }

    /// <summary>
    /// Owned when either question says so, the second being asked even when the first fails. "Not owned" needs both to have
    /// answered: otherwise the failure is thrown (undetermined).
    /// </summary>
    internal static bool OwnedInEither(Func<bool> listedAsOwned, Func<bool> inUserCollection)
    {
        Exception? failure = null;
        try { if (listedAsOwned()) return true; }
        catch (Exception error) when (IsStoreFailure(error)) { failure = error; }
        if (inUserCollection()) return true;
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        return false;
    }

    /// <summary>Waits for a StoreProductQueryResult (an ExtendedError is thrown) and looks for the owned full-license add-on in it.</summary>
    private static bool HasFullAddOn(nint operation, string expectedStoreId, bool inUserCollection, string what)
    {
        var result = WinRt.WaitForPointer(operation, TimeSpan.FromSeconds(10), CancellationToken.None, what);
        try
        {
            WinRt.Check(WinRt.CallForInt32(result, Store.ProductQueryResultExtendedError, "StoreProductQueryResult.ExtendedError"), what);
            var products = WinRt.CallForPointer(result, Store.ProductQueryResultProducts, "StoreProductQueryResult.Products");
            return AnyValue(products, Store.ProductsIterable, product => MatchesAddOn(
                inUserCollection || WinRt.CallForBoolean(product, Store.ProductIsInUserCollection, "StoreProduct.IsInUserCollection"),
                WinRt.CallForString(product, Store.ProductInAppOfferToken, "StoreProduct.InAppOfferToken"),
                WinRt.CallForString(product, Store.ProductStoreId, "StoreProduct.StoreId"),
                MsixPackage.FullLicenseAddOnProductId, expectedStoreId));
        }
        finally { WinRt.Release(result); }
    }

    /// <summary>Whether any value of an IMapView&lt;HSTRING, T&gt; (which is released) matches, walked as its IIterable of pairs.</summary>
    private static bool AnyValue(nint map, Guid iterableIid, Func<nint, bool> matches)
    {
        if (map == 0) return false;
        nint iterable = 0, iterator = 0;
        try
        {
            WinRt.Check(Marshal.QueryInterface(map, in iterableIid, out iterable), "IMapView (IIterable)");
            iterator = WinRt.CallForPointer(iterable, Store.IterableFirst, "IIterable.First");
            if (iterator == 0) return false;
            while (WinRt.CallForBoolean(iterator, Store.IteratorHasCurrent, "IIterator.HasCurrent"))
            {
                nint pair = 0, value = 0;
                try
                {
                    pair = WinRt.CallForPointer(iterator, Store.IteratorCurrent, "IIterator.Current");
                    value = WinRt.CallForPointer(pair, Store.KeyValuePairValue, "IKeyValuePair.Value");
                    if (value != 0 && matches(value)) return true;
                }
                finally
                {
                    WinRt.Release(value);
                    WinRt.Release(pair);
                }
                if (!WinRt.CallForBoolean(iterator, Store.IteratorMoveNext, "IIterator.MoveNext")) break;
            }
            return false;
        }
        finally
        {
            WinRt.Release(iterator);
            WinRt.Release(iterable);
            WinRt.Release(map);
        }
    }

    /// <summary>StoreContext.GetDefault(), created once under <see cref="ContextGate"/> and kept.</summary>
    internal static nint StoreContextInstance()
    {
        lock (ContextGate)
        {
            if (_storeContext != 0) return _storeContext;
            var statics = WinRt.Factory(Store.ContextClass, Store.ContextStatics);
            try { return _storeContext = WinRt.CallForPointer(statics, Store.ContextStaticsGetDefault, "StoreContext.GetDefault"); }
            finally { WinRt.Release(statics); }
        }
    }

    /// <summary>
    /// Purchases the durable full-license add-on via the Microsoft Store dialog owned by <paramref name="owner"/>.
    /// In simulated unlicensed mode (<c>CRYPTDRIVE_LICENSE_MODE=unlicensed</c> on a non-Store build), switches the
    /// running session to licensed via <see cref="SimulatePurchase"/> and returns <see cref="PurchaseOutcome.Purchased"/>.
    /// </summary>
    public static async Task<PurchaseOutcome> RequestPurchaseAsync(nint owner)
    {
        if (!FromStore)
        {
            if (ModeOverride() == false)
            {
                SimulatePurchase();
                return PurchaseOutcome.Purchased;
            }
            return PurchaseOutcome.NotAvailable;
        }
        var storeId = EffectiveAddOnStoreId;
        if (storeId.Length == 0 || MsixPackage.CurrentFullName() is null) return PurchaseOutcome.NotAvailable;
        var context = await Task.Run(StoreContextInstance);
        // Must initialize owner HWND and start RequestPurchaseAsync on the STA UI thread; wait off-UI thread.
        if (!InitializeWithWindow(context, owner)) return PurchaseOutcome.NotAvailable;
        var operation = WinRt.CallForPointer(context, Store.ContextRequestPurchaseAsync, storeId, "StoreContext.RequestPurchaseAsync");
        PurchaseOutcome outcome;
        var extendedError = 0;
        try
        {
            outcome = await Task.Run(() =>
            {
                var result = WinRt.WaitForPointer(operation, TimeSpan.FromHours(1), CancellationToken.None, "StoreContext.RequestPurchaseAsync");
                try
                {
                    var status = WinRt.CallForInt32(result, Store.PurchaseResultStatus, "StorePurchaseResult.Status");
                    extendedError = WinRt.CallForInt32(result, Store.PurchaseResultExtendedError, "StorePurchaseResult.ExtendedError");
                    if (extendedError < 0) Console.Error.WriteLine($"The Store's purchase said 0x{extendedError:X8}.");
                    return status switch
                    {
                        0 => PurchaseOutcome.Purchased,
                        1 => PurchaseOutcome.AlreadyPurchased,
                        2 => PurchaseOutcome.NotPurchased,
                        3 => PurchaseOutcome.NetworkError,
                        _ => PurchaseOutcome.ServerError
                    };
                }
                finally { WinRt.Release(result); }
            });
        }
        catch (OperationCanceledException error) when (!Cancellation.IsRequested(error, CancellationToken.None))
        {
            outcome = PurchaseOutcome.NotPurchased;
        }
        // The purchase first, so the read after it either confirms it or, still lagging, leaves it.
        await CompletePurchaseAsync(outcome, extendedError, RefreshAsync);
        return outcome;
    }

    /// <summary>
    /// Applies a completed Store purchase outcome and runs the follow-up refresh policy:
    /// cancel/error outcomes skip refresh; confirmed purchases (<paramref name="extendedError"/> &gt;= 0) refresh in the
    /// background without blocking the UI; owned outcomes with an error await refresh synchronously to recover.
    /// </summary>
    internal static async Task CompletePurchaseAsync(PurchaseOutcome outcome, int extendedError, Func<Task> refresh)
    {
        ApplyPurchase(outcome, extendedError);
        if (outcome is not (PurchaseOutcome.Purchased or PurchaseOutcome.AlreadyPurchased)) return;
        if (extendedError >= 0) _ = refresh();
        else await refresh();
    }

    /// <summary>
    /// The Store just said the add-on is owned (bought now or before): licensed, even while Windows' license cache and the
    /// user's collection do not have it yet (<see cref="_purchaseConfirmedPendingSync"/>). Reads already running are outdated.
    /// </summary>
    internal static void ApplyPurchase(PurchaseOutcome outcome, int extendedError)
    {
        if (outcome is not (PurchaseOutcome.Purchased or PurchaseOutcome.AlreadyPurchased) || extendedError < 0) return;
        Set(new LicenseState(true, LicenseSource.Store), ticket: null);
    }

    /// <summary>Switches a simulated unlicensed non-Store run to licensed, as a completed purchase would.</summary>
    public static void SimulatePurchase()
    {
        SynchronizationContext? context;
        lock (Gate)
        {
            _state = new LicenseState(true, LicenseSource.Simulated);
            context = _context;
        }
        Console.WriteLine("License: full (simulated purchase).");
        RaiseChanged(context);
    }

    internal static void ResetForTesting(LicenseState? state = null)
    {
        lock (Gate)
        {
            _generation++;
            _state = state ?? Initial();
            _readApplied = Interlocked.Increment(ref _readsStarted);
            _initialOnlineCheck = Task.CompletedTask;
            _initialOnlineCheckSource = null;
            _purchaseConfirmedPendingSync = false;
            _initialized = false;
            _context = null;
        }
    }

    /// <summary>IInitializeWithWindow.Initialize(owner): attaches the Store UI to PlainDrive's window.</summary>
    internal static bool InitializeWithWindow(nint context, nint owner)
    {
        if (owner == 0) return false;
        var iid = Store.InitializeWithWindow;
        if (Marshal.QueryInterface(context, in iid, out var initialize) < 0) return false;
        try
        {
            var result = WinRt.CallWithHandle(initialize, 3, owner);
            if (result < 0)
            {
                Console.Error.WriteLine($"IInitializeWithWindow.Initialize said 0x{result:X8}.");
                return false;
            }
            return true;
        }
        finally { WinRt.Release(initialize); }
    }

    /// <summary>
    /// Windows Store WinRT ABI IIDs and vtable slots, verified directly against Windows SDK 10.0.26100.0
    /// <c>windows.services.store.h</c> / <c>windows.services.store.idl</c> and <c>shobjidl_core.h</c>.
    /// </summary>
    private static class Store
    {
        public const string ContextClass = "Windows.Services.Store.StoreContext";
        // IStoreContextStatics {9c06ee5f-15c0-4e72-9330-d6191cebd19c}: GetDefault, GetForUser.
        public static readonly Guid ContextStatics = new("9c06ee5f-15c0-4e72-9330-d6191cebd19c");
        public const int ContextStaticsGetDefault = WinRt.FirstMethod;

        // IStoreContext {ac98b6be-f4fd-4912-babd-5035e5e8bcab}:
        // +0 get_User, +1 add_OfflineLicensesChanged, +2 remove_OfflineLicensesChanged,
        // +3 GetCustomerPurchaseIdAsync, +4 GetCustomerCollectionsIdAsync, +5 GetAppLicenseAsync,
        // +6 GetStoreProductForCurrentAppAsync, +7 GetStoreProductsAsync(kinds, storeIds), +8 GetAssociatedStoreProductsAsync,
        // +9 GetAssociatedStoreProductsWithPagingAsync, +10 GetUserCollectionAsync(kinds),
        // +11..+14 paging/consumable/optional-package methods, +15 RequestPurchaseAsync.
        public const int ContextOfflineLicensesChangedAdd = WinRt.FirstMethod + 1;
        public const int ContextGetAppLicenseAsync = WinRt.FirstMethod + 5;
        public const int ContextGetStoreProductsAsync = WinRt.FirstMethod + 7;
        public const int ContextGetUserCollectionAsync = WinRt.FirstMethod + 10;
        public const int ContextRequestPurchaseAsync = WinRt.FirstMethod + 15;

        // IStoreAppLicense {f389f9de-73c0-45ce-9bab-b2fe3e5eafd3}:
        // +0 get_SkuStoreId, +1 get_IsActive, +2 get_IsTrial, +3 get_ExpirationDate,
        // +4 get_ExtendedJsonData, +5 get_AddOnLicenses.
        public const int AppLicenseAddOnLicenses = WinRt.FirstMethod + 5;

        // IIterable<IKeyValuePair<HSTRING, StoreLicense>>: +0 First.
        public static readonly Guid AddOnLicensesIterable = new("ca8ba445-6f4d-5da9-95ee-42cf118def63");
        public const int IterableFirst = WinRt.FirstMethod;

        // IIterator<IKeyValuePair<HSTRING, StoreLicense>> {a1509348-6522-5062-ae86-cf595475926d}:
        // +0 get_Current, +1 get_HasCurrent, +2 MoveNext, +3 GetMany.
        public const int IteratorCurrent = WinRt.FirstMethod;
        public const int IteratorHasCurrent = WinRt.FirstMethod + 1;
        public const int IteratorMoveNext = WinRt.FirstMethod + 2;

        // IKeyValuePair<HSTRING, StoreLicense> {33eefc64-ef0c-5c8d-b620-476edf7df799}:
        // +0 get_Key, +1 get_Value.
        public const int KeyValuePairValue = WinRt.FirstMethod + 1;

        // IStoreLicense {26dc9579-4c4f-4f30-bc89-649f60e36055}:
        // +0 get_SkuStoreId, +1 get_IsActive, +2 get_ExpirationDate, +3 get_ExtendedJsonData, +4 get_InAppOfferToken.
        public const int StoreLicenseSkuStoreId = WinRt.FirstMethod;
        public const int StoreLicenseIsActive = WinRt.FirstMethod + 1;
        public const int StoreLicenseInAppOfferToken = WinRt.FirstMethod + 4;

        // IStoreProductQueryResult {d805e6c5-d456-4ff6-8049-9076d5165f73}: +0 get_Products, +1 get_ExtendedError.
        public const int ProductQueryResultProducts = WinRt.FirstMethod;
        public const int ProductQueryResultExtendedError = WinRt.FirstMethod + 1;

        // IIterable<IKeyValuePair<HSTRING, StoreProduct>>; its IIterator {0edb142c-9d04-532b-81e9-4c84ab09b34b} and
        // IKeyValuePair {0e89a311-437a-5957-9593-8ed64511545b} have the slots of StoreLicense's above.
        public static readonly Guid ProductsIterable = new("78a33722-abfb-57c0-853f-5616a3ab8d57");

        // IStoreProduct {320e2c52-d760-450a-a42b-67d1e901ac90}:
        // +0 get_StoreId, +1..+9 (language, title, ..., get_Skus), +10 get_IsInUserCollection, +11..+16, +17 get_InAppOfferToken.
        public const int ProductStoreId = WinRt.FirstMethod;
        public const int ProductIsInUserCollection = WinRt.FirstMethod + 10;
        public const int ProductInAppOfferToken = WinRt.FirstMethod + 17;

        // IStorePurchaseResult {add28552-f96a-463d-a7bb-c20b4fca6952}: +0 get_Status, +1 get_ExtendedError.
        public const int PurchaseResultStatus = WinRt.FirstMethod;
        public const int PurchaseResultExtendedError = WinRt.FirstMethod + 1;

        // TypedEventHandler<StoreContext, IInspectable>.
        public static readonly Guid LicensesChangedHandler = new("d5a00ac7-082d-547c-a04b-2540c1cde97a");
        // IInitializeWithWindow (shobjidl_core.h): QueryInterface, AddRef, Release, Initialize(HWND).
        public static readonly Guid InitializeWithWindow = new("3e68d4bd-7135-4d10-8018-9fb6d9f33fa1");
    }
}
