using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The Microsoft Store's package: how a process is told apart from the Velopack install, the Store's identifiers,
/// no self-update in it, and how the full license is read. Nothing here asks the Store anything: the kind is set for the
/// test's own flow.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class StorePackageTests
{
    private const string StoreFullName = "hinatamaxxx.PlainDrive_0.21.0.0_x64__5ge8cg72y6bre";
    private const string SparseFullName = "hinatamaxxx.PlainDrive_0.21.0.0_x64__q6e1yb1d0h7bc";

    [Theory]
    [InlineData(null, false, null, PackageKind.None)]
    [InlineData(null, true, null, PackageKind.None)]
    [InlineData(SparseFullName, true, null, PackageKind.Sparse)]
    [InlineData(StoreFullName, false, null, PackageKind.Store)]
    [InlineData(null, false, "store", PackageKind.Store)]
    [InlineData(null, false, " MSIX ", PackageKind.Store)]
    [InlineData(StoreFullName, false, "none", PackageKind.None)]
    [InlineData(StoreFullName, false, "velopack", PackageKind.Sparse)]
    [InlineData(StoreFullName, false, "something else", PackageKind.Store)]
    [InlineData("", false, "", PackageKind.None)]
    public void A_process_is_told_apart_by_its_identity_and_where_it_runs_from(string? fullName, bool velopack, string? overrideValue, PackageKind kind) =>
        Assert.Equal(kind, MsixPackage.Classify(fullName, velopack, overrideValue));

    [Fact]
    public void The_family_name_is_the_one_partner_center_gave_for_the_publisher()
    {
        // Windows forms the family name's second half from the publisher: it must be the reserved one.
        Assert.Equal(MsixPackage.StoreFamilyName, $"{MsixPackage.IdentityName}_{MsixPackage.PublisherId(MsixPackage.StorePublisher)}");
        Assert.Equal("hinatamaxxx.PlainDrive_5ge8cg72y6bre", MsixPackage.StoreFamilyName);
        Assert.Equal(AppBrand.StoreProductId, MsixPackage.StoreProductId);
        Assert.Equal(AppBrand.FullLicenseAddOnStoreId, MsixPackage.FullLicenseAddOnStoreId);
        Assert.NotEqual("9PDQ866BBNL0", MsixPackage.StoreProductId);
        Assert.NotEqual("9MX7KCVV53L5", MsixPackage.FullLicenseAddOnStoreId);
        Assert.DoesNotContain("9PDQ866BBNL0", MsixPackage.StoreProtocolLink);
        Assert.DoesNotContain("9PDQ866BBNL0", MsixPackage.StoreUrl);
        Assert.Equal("9NVXQS885BFS", MsixPackage.StoreProductId);
        Assert.Equal("9NZNNJ04829M", MsixPackage.FullLicenseAddOnStoreId);
        Assert.Equal("ms-windows-store://pdp/?productid=9NVXQS885BFS", MsixPackage.StoreProtocolLink);
        Assert.Equal("https://apps.microsoft.com/detail/9NVXQS885BFS", MsixPackage.StoreUrl);
        Assert.Equal("FullLicense", MsixPackage.FullLicenseAddOnProductId);
        Assert.NotEqual("9MX7KCVV53L5", StoreLicense.EffectiveAddOnStoreId);
    }

    [Fact]
    public void The_stores_package_never_updates_itself()
    {
        MsixPackage.KindForTesting.Value = PackageKind.Store;
        try
        {
            Assert.True(MsixPackage.IsStorePackage);
            Assert.True(AppUpdater.UpdatedByStore);
        }
        finally { MsixPackage.KindForTesting.Value = null; }
        Assert.True(AppUpdater.UpdatedByStore);
    }

    [Fact]
    public void No_build_shows_the_experimental_features_unless_asked_with_the_environment_variable() =>
        Assert.Equal(Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar) == "1", VaultCatalog.ExperimentalFeatures);

    /// <summary>
    /// The Store's manifest is the app alone: no COM server, no Explorer context menu (uploading is CryptDrive's own
    /// explorer's), and only runFullTrust among the restricted capabilities.
    /// </summary>
    [Fact]
    public void The_stores_manifest_declares_no_explorer_extension()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var manifestPath = Path.Combine(folder!.FullName, "src", "CryptDrive", "StorePackage", "AppxManifest.xml");
        var document = System.Xml.Linq.XDocument.Load(manifestPath);
        var names = document.Descendants().Select(element => element.Name.LocalName).ToHashSet();
        Assert.DoesNotContain("ComServer", names);
        Assert.DoesNotContain("FileExplorerContextMenus", names);
        Assert.Contains("StartupTask", names);
        Assert.Equal(["runFullTrust"], document.Descendants().Where(element => element.Name.LocalName == "Capability").Select(element => (string?)element.Attribute("Name")));
        Assert.Equal(
            ["ja-jp", "en-us", "zh-hans", "zh-hant", "ko-kr", "es-es", "pt-br", "fr-fr", "de-de", "id-id", "th-th", "vi-vn"],
            document.Descendants().Where(element => element.Name.LocalName == "Resource").Select(element => (string?)element.Attribute("Language")));
        var appManifestPath = Path.Combine(folder!.FullName, "src", "CryptDrive", "app.manifest");
        Assert.True(File.Exists(appManifestPath), "src/CryptDrive/app.manifest must exist.");
        var appManifest = System.Xml.Linq.XDocument.Load(appManifestPath);
        Assert.Equal("true", appManifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "longPathAware")?.Value);
        var allValues = document.Descendants()
            .SelectMany(element => element.Attributes().Select(attr => attr.Value).Append(element.Value))
            .ToList();
        Assert.DoesNotContain(allValues, v => v.Contains("CryptDrive.Shell", StringComparison.Ordinal));
        Assert.DoesNotContain(allValues, v => v.Contains("rclone", StringComparison.Ordinal));
    }

    [Fact]
    public void The_stores_manifest_declares_explorer_application_and_assets()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "CryptDrive.slnx"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var manifestPath = Path.Combine(folder!.FullName, "src", "CryptDrive", "StorePackage", "AppxManifest.xml");
        var document = System.Xml.Linq.XDocument.Load(manifestPath);
        var apps = document.Descendants().Where(element => element.Name.LocalName == "Application").ToList();
        Assert.Equal(2, apps.Count);
        var primary = Assert.Single(apps, app => (string?)app.Attribute("Id") == AppBrand.Name);
        Assert.Equal(AppBrand.ExeName, (string?)primary.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)primary.Attribute("EntryPoint"));
        Assert.Equal("gui", (string?)primary.Attributes().FirstOrDefault(attr => attr.Name.LocalName == "Parameters"));
        var explorer = Assert.Single(apps, app => (string?)app.Attribute("Id") == "Explorer");
        Assert.Equal(AppBrand.ExeName, (string?)explorer.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)explorer.Attribute("EntryPoint"));
        Assert.Equal("explore", (string?)explorer.Attributes().FirstOrDefault(attr => attr.Name.LocalName == "Parameters"));
        var visual = Assert.Single(explorer.Elements(), element => element.Name.LocalName == "VisualElements");
        Assert.Equal(@"Assets\ExplorerSquare44x44Logo.png", (string?)visual.Attribute("Square44x44Logo"));
        Assert.Equal(@"Assets\ExplorerSquare150x150Logo.png", (string?)visual.Attribute("Square150x150Logo"));
        var tile = Assert.Single(visual.Elements(), element => element.Name.LocalName == "DefaultTile");
        Assert.Equal(@"Assets\ExplorerSquare71x71Logo.png", (string?)tile.Attribute("Square71x71Logo"));

        var assets = Path.Combine(folder.FullName, "src", "CryptDrive", "StorePackage", "Assets");
        Assert.NotEmpty(Directory.GetFiles(assets, "ExplorerSquare44x44Logo.targetsize-*.png"));
        Assert.NotEmpty(Directory.GetFiles(assets, "ExplorerSquare44x44Logo.scale-*.png"));
        Assert.NotEmpty(Directory.GetFiles(assets, "ExplorerSquare71x71Logo.scale-*.png"));
        Assert.NotEmpty(Directory.GetFiles(assets, "ExplorerSquare150x150Logo.scale-*.png"));
    }

    [Fact]
    public void WindowIdentity_sets_relaunch_properties_when_unpackaged_and_packaged_app_ids_in_store_mode()
    {
        Assert.Equal(WindowIdentity.Settings, WindowIdentity.EffectiveId(WindowIdentity.Settings));
        Assert.Equal(WindowIdentity.Explorer, WindowIdentity.EffectiveId(WindowIdentity.Explorer));

        MsixPackage.KindForTesting.Value = PackageKind.Store;
        try
        {
            Assert.Equal($"{MsixPackage.StoreFamilyName}!{AppBrand.Name}", WindowIdentity.EffectiveId(WindowIdentity.Settings));
            Assert.Equal($"{MsixPackage.StoreFamilyName}!Explorer", WindowIdentity.EffectiveId(WindowIdentity.Explorer));
        }
        finally { MsixPackage.KindForTesting.Value = null; }

        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var exe = Environment.ProcessPath!;
                // Unpackaged Explorer window: sets ID + RelaunchCommand/Icon/DisplayName.
                var explorerWindow = new System.Windows.Window { Width = 1, Height = 1, ShowInTaskbar = false };
                try
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(explorerWindow).EnsureHandle();
                    Assert.True(WindowIdentity.Set(handle, WindowIdentity.Explorer));
                    Assert.Equal(WindowIdentity.Explorer, WindowIdentity.GetProperty(handle, 5));
                    Assert.Equal($"\"{exe}\" explore", WindowIdentity.GetProperty(handle, 2));
                    Assert.Equal($"{AppIcon.ExplorerIconFile},0", WindowIdentity.GetProperty(handle, 3));
                    Assert.True(File.Exists(AppIcon.ExplorerIconFile));
                    Assert.Equal(CryptDrive.Localization.Loc.T("PlainDrive エクスプローラー"), WindowIdentity.GetProperty(handle, 4));
                    WindowIdentity.Clear(handle);
                    Assert.Null(WindowIdentity.GetProperty(handle, 2));
                    Assert.Null(WindowIdentity.GetProperty(handle, 3));
                    Assert.Null(WindowIdentity.GetProperty(handle, 4));
                    Assert.Null(WindowIdentity.GetProperty(handle, 5));
                }
                finally { explorerWindow.Close(); }

                // Unpackaged Settings window: sets ID + RelaunchCommand/Icon/DisplayName.
                var settingsWindow = new System.Windows.Window { Width = 1, Height = 1, ShowInTaskbar = false };
                try
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(settingsWindow).EnsureHandle();
                    Assert.True(WindowIdentity.Set(handle, WindowIdentity.Settings));
                    Assert.Equal(WindowIdentity.Settings, WindowIdentity.GetProperty(handle, 5));
                    Assert.Equal($"\"{exe}\" settings", WindowIdentity.GetProperty(handle, 2));
                    Assert.Equal($"{AppIcon.IconFile},0", WindowIdentity.GetProperty(handle, 3));
                    Assert.True(File.Exists(AppIcon.IconFile));
                    Assert.Equal(AppBrand.Name, WindowIdentity.GetProperty(handle, 4));
                }
                finally { settingsWindow.Close(); }

                // Store MSIX mode: writes PackageFamilyName!Explorer only (manifest provides icon & launch params).
                MsixPackage.KindForTesting.Value = PackageKind.Store;
                var packagedWindow = new System.Windows.Window { Width = 1, Height = 1, ShowInTaskbar = false };
                try
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(packagedWindow).EnsureHandle();
                    Assert.True(WindowIdentity.Set(handle, WindowIdentity.Explorer));
                    Assert.Equal($"{MsixPackage.StoreFamilyName}!Explorer", WindowIdentity.GetProperty(handle, 5));
                    Assert.Null(WindowIdentity.GetProperty(handle, 2));
                    Assert.Null(WindowIdentity.GetProperty(handle, 3));
                    Assert.Null(WindowIdentity.GetProperty(handle, 4));
                }
                finally
                {
                    packagedWindow.Close();
                    MsixPackage.KindForTesting.Value = null;
                }
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    // IUnknown/IInspectable slots, then the interface's own (WinRt.FirstMethod = 6).
    private const int First = 6, Current = 6, HasCurrent = 7, MoveNext = 8, GetManySlot = 9;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetIidsCall(nint self, out uint count, out nint iids);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetManyCall(nint self, uint capacity, [Out] nint[]? items, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetManyWithoutCountCall(nint self, uint capacity, [Out] nint[] items, nint count);

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * nint.Size));

    /// <summary>How many references are left (an AddRef and its Release, which says the count).</summary>
    private static int References(nint instance)
    {
        Marshal.AddRef(instance);
        return Marshal.Release(instance);
    }

    [Fact]
    public void The_string_iterable_answers_the_inspectable_and_agile_interfaces_and_is_freed_with_its_last_reference()
    {
        var iterable = WinRtStringIterable.Create("Durable");
        var iterator = WinRt.CallForPointer(iterable, First, "First");
        foreach (var (instance, own, other, name) in new[]
        {
            (iterable, WinRtStringIterable.Iterable, WinRtStringIterable.Iterator, "Windows.Foundation.Collections.IIterable`1<String>"),
            (iterator, WinRtStringIterable.Iterator, WinRtStringIterable.Iterable, "Windows.Foundation.Collections.IIterator`1<String>")
        })
        {
            foreach (var iid in new[] { WinRt.IUnknown, WinRt.IInspectable, WinRt.IAgileObject, own })
            {
                Assert.Equal(0, Marshal.QueryInterface(instance, in iid, out var same));
                Assert.Equal(instance, same);
                Assert.Equal(2, References(instance));
                Assert.Equal(1, Marshal.Release(same));
            }
            Assert.Equal(unchecked((int)0x80004002), Marshal.QueryInterface(instance, in other, out var none));
            Assert.Equal(0, none);

            Assert.Equal(0, Method<GetIidsCall>(instance, 3)(instance, out var count, out var iids));
            Assert.Equal(1u, count);
            Assert.Equal(own, Marshal.PtrToStructure<Guid>(iids));
            Marshal.FreeCoTaskMem(iids);
            Assert.Equal(name, WinRt.CallForString(instance, 4, "GetRuntimeClassName"));
            Assert.Equal(0, WinRt.CallForInt32(instance, 5, "GetTrustLevel"));
        }

        // The iterator outlives the iterable it came from.
        Assert.Equal(0, Marshal.Release(iterable));
        Assert.Equal("Durable", WinRt.CallForString(iterator, Current, "Current"));
        Assert.Equal(0, Marshal.Release(iterator));
    }

    [Fact]
    public void The_string_iterable_is_walked_and_copied_with_strings_the_caller_deletes()
    {
        var iterable = WinRtStringIterable.Create("Durable", "", "9TESTADDON01");
        var iterator = WinRt.CallForPointer(iterable, First, "First");
        // Each Current is a string of its own: deleting one (CallForString does) leaves the next whole.
        Assert.Equal("Durable", WinRt.CallForString(iterator, Current, "Current"));
        Assert.Equal("Durable", WinRt.CallForString(iterator, Current, "Current"));
        Assert.True(WinRt.CallForBoolean(iterator, HasCurrent, "HasCurrent"));
        Assert.True(WinRt.CallForBoolean(iterator, MoveNext, "MoveNext"));
        Assert.Equal("", WinRt.CallForString(iterator, Current, "Current"));
        Assert.True(WinRt.CallForBoolean(iterator, MoveNext, "MoveNext"));
        Assert.Equal("9TESTADDON01", WinRt.CallForString(iterator, Current, "Current"));
        Assert.False(WinRt.CallForBoolean(iterator, MoveNext, "MoveNext"));
        Assert.False(WinRt.CallForBoolean(iterator, MoveNext, "MoveNext"));
        Assert.False(WinRt.CallForBoolean(iterator, HasCurrent, "HasCurrent"));
        Assert.Equal(unchecked((int)0x8000000B), Assert.Throws<COMException>(() => WinRt.CallForString(iterator, Current, "Current")).HResult);
        Assert.Equal(0, Marshal.Release(iterator));

        // GetMany goes on from where the iterator is, and stops at the end.
        iterator = WinRt.CallForPointer(iterable, First, "First");
        var many = Method<GetManyCall>(iterator, GetManySlot);
        var items = new nint[2];
        Assert.Equal(0, many(iterator, 2, items, out var copied));
        Assert.Equal(2u, copied);
        Assert.Equal(["Durable", ""], items.Select(WinRt.TakeString));
        Assert.Equal(0, many(iterator, 2, items, out copied));
        Assert.Equal(1u, copied);
        Assert.Equal("9TESTADDON01", WinRt.TakeString(items[0]));
        Assert.Equal(0, many(iterator, 2, items, out copied));
        Assert.Equal(0u, copied);
        Assert.Equal(0, Marshal.Release(iterator));

        // The slots past the last string are cleared, and a missing buffer or count is refused without moving the iterator.
        iterator = WinRt.CallForPointer(iterable, First, "First");
        many = Method<GetManyCall>(iterator, GetManySlot);
        const int pointerMissing = unchecked((int)0x80004003); // E_POINTER
        Assert.Equal(pointerMissing, many(iterator, 2, null, out copied));
        Assert.Equal(0u, copied);
        Assert.Equal(pointerMissing, Method<GetManyWithoutCountCall>(iterator, GetManySlot)(iterator, 2, items, 0));
        Assert.Equal(0, many(iterator, 0, null, out copied));
        Assert.Equal(0u, copied);
        var slots = new nint[] { -1, -1, -1, -1, -1 };
        Assert.Equal(0, many(iterator, 5, slots, out copied));
        Assert.Equal(3u, copied);
        Assert.Equal(["Durable", "", "9TESTADDON01"], slots.Take(3).Select(WinRt.TakeString));
        Assert.Equal([0, 0], slots.Skip(3));
        slots = [-1, -1];
        Assert.Equal(0, many(iterator, 2, slots, out copied));
        Assert.Equal(0u, copied);
        Assert.Equal([0, 0], slots);
        Assert.Equal(0, Marshal.Release(iterator));

        var empty = WinRtStringIterable.Create();
        iterator = WinRt.CallForPointer(empty, First, "First");
        Assert.False(WinRt.CallForBoolean(iterator, HasCurrent, "HasCurrent"));
        Assert.False(WinRt.CallForBoolean(iterator, MoveNext, "MoveNext"));
        Assert.Equal(0, Marshal.Release(iterator));
        Assert.Equal(0, Marshal.Release(empty));
        Assert.Equal(0, Marshal.Release(iterable));
    }

    /// <summary>Windows itself walks the iterable: a number formatter made for its languages (no network, no Store).</summary>
    [Fact]
    public void Windows_reads_the_string_iterable()
    {
        var iterable = WinRtStringIterable.Create("ja-JP", "en-US");
        var region = WinRt.HString("JP");
        // IDecimalFormatterFactory: +0 CreateDecimalFormatter(languages, region). windows.globalization.numberformatting.idl
        var factory = WinRt.Factory("Windows.Globalization.NumberFormatting.DecimalFormatter", new("0D018C9A-E393-46B8-B830-7A69C8F89FBB"));
        var formatter = WinRt.CallForPointer(factory, 6, iterable, region, "CreateDecimalFormatter");
        // INumberFormatterOptions: +0 get_Languages (IVectorView<HSTRING>: +0 GetAt, +1 get_Size).
        var optionsId = new Guid("80332D21-AEE1-4A39-BAA2-07ED8C96DAF6");
        Assert.Equal(0, Marshal.QueryInterface(formatter, in optionsId, out var options));
        var languages = WinRt.CallForPointer(options, 6, "Languages");
        Assert.Equal(2, WinRt.CallForInt32(languages, 7, "Size"));
        Assert.Equal("ja-JP", WinRt.TakeString(WinRt.CallForPointer(languages, 6, 0, "GetAt")));
        Assert.Equal("en-US", WinRt.TakeString(WinRt.CallForPointer(languages, 6, 1, "GetAt")));
        foreach (var instance in new[] { languages, options, formatter, factory }) WinRt.Release(instance);
        WinRt.TakeString(region);
        Assert.Equal(0, Marshal.Release(iterable));
    }

    [Theory]
    [InlineData(true, "", "9TESTADDON01", "9TESTADDON01", true)]
    [InlineData(true, "", "9TESTADDON01/0010", "9TESTADDON01", true)]
    [InlineData(true, "FullLicense", "", "9TESTADDON01", true)]
    [InlineData(true, "FullLicense", "", "", true)]
    [InlineData(false, "FullLicense", "9TESTADDON01", "9TESTADDON01", false)]
    [InlineData(true, "", "", "9TESTADDON01", false)]
    [InlineData(true, "", "9TESTADDON01", "", false)]
    [InlineData(true, "OtherAddOn", "9OTHERAPP001", "9TESTADDON01", false)]
    [InlineData(true, "OtherAddOn", "9TESTADDON010", "9TESTADDON01", false)]
    public void Only_the_owned_full_license_add_on_matches(bool owned, string token, string storeId, string expectedStoreId, bool matches) =>
        Assert.Equal(matches, StoreLicense.MatchesAddOn(owned, token, storeId, MsixPackage.FullLicenseAddOnProductId, expectedStoreId));

    [Fact]
    public async Task The_store_is_asked_only_when_windows_cache_has_no_add_on_and_a_failure_is_no_answer()
    {
        var licensed = new LicenseState(true, LicenseSource.Store);
        var unpaid = new LicenseState(false, LicenseSource.Store);
        Assert.Equal(licensed, StoreLicense.Read(() => true, () => throw new InvalidOperationException("The Store was asked.")));
        Assert.Equal(licensed, StoreLicense.Read(() => false, () => true));
        Assert.Equal(unpaid, StoreLicense.Read(() => false, () => false));
        try
        {
            foreach (var failure in new Exception[] { new COMException("offline", unchecked((int)0x80072EE7)), new TimeoutException() })
            {
                Task FailedRead() => Refresh(() => throw failure);
                // Never verified: stays unlicensed.
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                await FailedRead();
                Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
                // Restored from the Store, then a failure: stays licensed. The Store's "not owned" ends it.
                await Refresh(() => true);
                Assert.Equal(licensed, StoreLicense.Current);
                await FailedRead();
                Assert.Equal(licensed, StoreLicense.Current);
                await Refresh(() => false);
                Assert.Equal(unpaid, StoreLicense.Current);
            }
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    /// <summary>The full check of a PC whose license cache has no add-on, with the Store's answer.</summary>
    private static Task Refresh(Func<bool> ownedInStore) => StoreLicense.RefreshCoreAsync(() => false, ownedInStore, checkOnline: true);

    [Fact]
    public async Task The_users_collection_is_asked_even_when_the_add_on_itself_could_not_be()
    {
        Assert.True(StoreLicense.OwnedInEither(() => true, () => throw new InvalidOperationException("The collection was asked.")));
        Assert.True(StoreLicense.OwnedInEither(() => false, () => true));
        Assert.False(StoreLicense.OwnedInEither(() => false, () => false));
        try
        {
            foreach (var failure in new Exception[]
                { new COMException("offline", unchecked((int)0x80072EE7)), new TimeoutException(), new InvalidCastException(), new OperationCanceledException() })
            {
                Func<bool> fails = () => throw failure;
                StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                // Either one failed and the other has no add-on: no answer.
                await Refresh(() => StoreLicense.OwnedInEither(fails, () => false));
                Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
                await Refresh(() => StoreLicense.OwnedInEither(() => false, fails));
                Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
                // The first failed, the collection has it: licensed, and later failures keep it.
                await Refresh(() => StoreLicense.OwnedInEither(fails, () => true));
                Assert.Equal(new LicenseState(true, LicenseSource.Store), StoreLicense.Current);
                await Refresh(() => StoreLicense.OwnedInEither(fails, () => false));
                await Refresh(() => StoreLicense.OwnedInEither(fails, fails));
                Assert.Equal(new LicenseState(true, LicenseSource.Store), StoreLicense.Current);
            }
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    [Fact]
    public async Task Startup_waits_for_windows_cache_alone_and_the_store_answers_later()
    {
        var licensed = new LicenseState(true, LicenseSource.Store);
        using var storeAnswers = new ManualResetEventSlim();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => changed.TrySetResult();
        StoreLicense.Changed += OnChanged;
        try
        {
            // In the cache: licensed, and the Store is not asked.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var asked = 0;
            await StoreLicense.StartAsync(() => true, () => { Interlocked.Increment(ref asked); return false; });
            Assert.Equal(licensed, StoreLicense.Current);
            Assert.Equal(0, asked);

            // Not in the cache: startup goes on (still unverified) while the Store is asked, whose answer then comes by itself.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await StoreLicense.StartAsync(() => false, () => { storeAnswers.Wait(); return true; }).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
            Assert.False(changed.Task.IsCompleted);
            storeAnswers.Set();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(licensed, StoreLicense.Current);

            // A full check is over only when the Store has answered.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            storeAnswers.Reset();
            var refresh = Refresh(() => { storeAnswers.Wait(); return true; });
            Assert.False(refresh.IsCompleted);
            storeAnswers.Set();
            await refresh;
            Assert.Equal(licensed, StoreLicense.Current);
        }
        finally
        {
            storeAnswers.Set();
            StoreLicense.Changed -= OnChanged;
            StoreLicense.ResetForTesting();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_confirmed_purchase_outlives_lagging_reads_until_a_read_has_seen_it(bool alreadyLicensed)
    {
        var licensed = new LicenseState(true, LicenseSource.Store);
        using var oldReadAnswers = new ManualResetEventSlim();
        try
        {
            StoreLicense.ResetForTesting(alreadyLicensed ? licensed : LicenseState.Unlicensed);
            // A read already running when the purchase is confirmed is outdated, whatever it says.
            var oldRead = Refresh(() => { oldReadAnswers.Wait(); return true; });
            StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
            Assert.Equal(licensed, StoreLicense.Current);
            oldReadAnswers.Set();
            await oldRead;
            // Newer reads that do not have the purchase yet, or fail, do not take it away.
            await Refresh(() => false);
            await Refresh(() => throw new TimeoutException());
            await Refresh(() => false);
            Assert.Equal(licensed, StoreLicense.Current);
            // Once a read has seen it, "not owned" is a refund again.
            await Refresh(() => true);
            Assert.Equal(licensed, StoreLicense.Current);
            await Refresh(() => false);
            Assert.Equal(new LicenseState(false, LicenseSource.Store), StoreLicense.Current);
        }
        finally
        {
            oldReadAnswers.Set();
            StoreLicense.ResetForTesting();
        }
    }

    [Theory]
    [InlineData(PurchaseOutcome.Purchased, 0, true)]
    [InlineData(PurchaseOutcome.AlreadyPurchased, 0, true)]
    [InlineData(PurchaseOutcome.Purchased, unchecked((int)0x80072EE7), false)]
    [InlineData(PurchaseOutcome.AlreadyPurchased, unchecked((int)0x80072EE7), false)]
    [InlineData(PurchaseOutcome.NotPurchased, 0, false)]
    [InlineData(PurchaseOutcome.NetworkError, 0, false)]
    [InlineData(PurchaseOutcome.ServerError, 0, false)]
    public async Task A_purchase_the_store_confirmed_is_licensed_even_while_the_reads_lag(PurchaseOutcome outcome, int extendedError, bool licensed)
    {
        try
        {
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            await Refresh(() => false);
            StoreLicense.ApplyPurchase(outcome, extendedError);
            Assert.Equal(new LicenseState(licensed, LicenseSource.Store), StoreLicense.Current);
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    [Fact]
    public async Task Online_read_falls_back_to_store_when_local_cache_throws_and_stays_undetermined_if_store_says_false()
    {
        var clipSvcFailure = new COMException("ClipSVC unavailable", unchecked((int)0x80070422));
        Func<bool> cacheFails = () => throw clipSvcFailure;
        var licensed = new LicenseState(true, LicenseSource.Store);

        // Local cache throws, online Store confirms ownership -> restored.
        Assert.Equal(licensed, StoreLicense.Read(cacheFails, () => true, checkOnline: true));
        // Local cache throws, online Store returns false -> rethrows ClipSVC failure (undetermined).
        var thrown = Assert.Throws<COMException>(() => StoreLicense.Read(cacheFails, () => false, checkOnline: true));
        Assert.Same(clipSvcFailure, thrown);

        try
        {
            // Never verified: local failure + Store false stays fail-closed (Unlicensed).
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            await StoreLicense.RefreshCoreAsync(cacheFails, () => false, checkOnline: true);
            Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);

            // Local failure + Store true restores license.
            await StoreLicense.RefreshCoreAsync(cacheFails, () => true, checkOnline: true);
            Assert.Equal(licensed, StoreLicense.Current);

            // Already verified: subsequent local failure + Store false preserves verified license.
            await StoreLicense.RefreshCoreAsync(cacheFails, () => false, checkOnline: true);
            Assert.Equal(licensed, StoreLicense.Current);
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    [Theory]
    [InlineData(PurchaseOutcome.NotPurchased)]
    [InlineData(PurchaseOutcome.NetworkError)]
    [InlineData(PurchaseOutcome.ServerError)]
    [InlineData(PurchaseOutcome.NotAvailable)]
    public async Task Purchase_cancel_or_error_skips_follow_up_refresh(PurchaseOutcome outcome)
    {
        try
        {
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var refreshCalls = 0;
            await StoreLicense.CompletePurchaseAsync(outcome, 0, () =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.CompletedTask;
            });
            Assert.Equal(0, refreshCalls);
            Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    [Theory]
    [InlineData(PurchaseOutcome.Purchased)]
    [InlineData(PurchaseOutcome.AlreadyPurchased)]
    public async Task Confirmed_purchase_refreshes_in_background_while_error_outcome_awaits_refresh(PurchaseOutcome outcome)
    {
        try
        {
            // extendedError >= 0: licensed immediately, refresh starts in background without blocking return.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var bgRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bgCalls = 0;
            await StoreLicense.CompletePurchaseAsync(outcome, 0, () =>
            {
                Interlocked.Increment(ref bgCalls);
                return bgRefresh.Task;
            }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, bgCalls);
            Assert.False(bgRefresh.Task.IsCompleted);
            Assert.Equal(new LicenseState(true, LicenseSource.Store), StoreLicense.Current);
            bgRefresh.SetResult();

            // extendedError < 0: awaits refresh synchronously so server-side ownership can still recover.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var syncRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var syncCalls = 0;
            var completeTask = StoreLicense.CompletePurchaseAsync(outcome, unchecked((int)0x80072EE7), () =>
            {
                Interlocked.Increment(ref syncCalls);
                return syncRefresh.Task;
            });
            Assert.Equal(1, syncCalls);
            Assert.False(completeTask.IsCompleted);
            syncRefresh.SetResult();
            await completeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { StoreLicense.ResetForTesting(); }
    }

    [Fact]
    public async Task StartAsync_exposes_InitialOnlineCheck_and_ResetForTesting_rejects_stale_in_flight_reads()
    {
        using var localStarted = new ManualResetEventSlim();
        using var releaseLocal = new ManualResetEventSlim();
        using var staleReadStarted = new ManualResetEventSlim();
        using var releaseStaleRead = new ManualResetEventSlim();
        using var releaseOnlineCheck = new ManualResetEventSlim();
        try
        {
            // InitialOnlineCheck is already incomplete from StartAsync entry while the local read is still blocked,
            // and stays incomplete until the follow-up online read finishes.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var startTask = StoreLicense.StartAsync(() =>
            {
                localStarted.Set();
                releaseLocal.Wait();
                return false;
            }, () =>
            {
                releaseOnlineCheck.Wait();
                return true;
            });
            var startupCheck = StoreLicense.InitialOnlineCheck;
            Assert.False(startupCheck.IsCompleted);
            Assert.True(localStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(startupCheck.IsCompleted);

            releaseLocal.Set();
            await startTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(startupCheck, StoreLicense.InitialOnlineCheck);
            Assert.False(startupCheck.IsCompleted);

            releaseOnlineCheck.Set();
            await startupCheck.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(startupCheck.IsCompleted);
            Assert.Equal(new LicenseState(true, LicenseSource.Store), StoreLicense.Current);

            // When the local cache confirms ownership, InitialOnlineCheck starts incomplete and completes with StartAsync.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            localStarted.Reset();
            releaseLocal.Reset();
            var localHitStart = StoreLicense.StartAsync(() =>
            {
                localStarted.Set();
                releaseLocal.Wait();
                return true;
            }, () => throw new InvalidOperationException("Online check should not run on local cache hit."));
            var localHitCheck = StoreLicense.InitialOnlineCheck;
            Assert.False(localHitCheck.IsCompleted);
            Assert.True(localStarted.Wait(TimeSpan.FromSeconds(10)));
            releaseLocal.Set();
            await localHitStart.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(localHitCheck.IsCompleted);
            Assert.Equal(new LicenseState(true, LicenseSource.Store), StoreLicense.Current);

            // A read already in flight before ResetForTesting must never overwrite the post-reset state.
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var staleRead = StoreLicense.RefreshCoreAsync(() => false, () =>
            {
                staleReadStarted.Set();
                releaseStaleRead.Wait();
                return true;
            }, checkOnline: true);
            Assert.True(staleReadStarted.Wait(TimeSpan.FromSeconds(10)));

            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            Assert.True(StoreLicense.InitialOnlineCheck.IsCompleted);
            releaseStaleRead.Set();
            await staleRead.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
        }
        finally
        {
            releaseLocal.Set();
            releaseOnlineCheck.Set();
            releaseStaleRead.Set();
            StoreLicense.ResetForTesting();
        }
    }

    [Theory]
    [InlineData(TrayStartMode.Window, null, 0, false)]
    [InlineData(TrayStartMode.Hidden, null, 0, false)]
    [InlineData(TrayStartMode.Window, new[] { "settings" }, 0, false)]
    [InlineData(TrayStartMode.Hidden, new[] { "settings" }, 0, false)]
    [InlineData(TrayStartMode.Window, null, 1, true)]
    [InlineData(TrayStartMode.Hidden, null, 2, true)]
    [InlineData(TrayStartMode.Open, null, 0, true)]
    [InlineData(TrayStartMode.Hidden, new[] { "explore" }, 0, true)]
    [InlineData(TrayStartMode.Hidden, new[] { "explore", "vault-1" }, 0, true)]
    [InlineData(TrayStartMode.Hidden, new[] { "add-vault" }, 0, true)]
    public void Startup_waits_for_initial_online_license_only_for_existing_vaults_or_explicit_intents(
        TrayStartMode mode, string[]? request, int vaultCount, bool expected) =>
        Assert.Equal(expected, TrayApplication.ShouldWaitForInitialOnlineLicense(mode, request, vaultCount));

    [Theory]
    [InlineData(new string[0], true, false, TrayStartMode.Window)]
    [InlineData(new string[0], true, true, TrayStartMode.Hidden)]
    [InlineData(new string[0], false, false, TrayStartMode.Open)]
    [InlineData(new string[0], false, true, TrayStartMode.Open)]
    [InlineData(new[] { "gui" }, true, false, TrayStartMode.Window)]
    [InlineData(new[] { "gui" }, false, false, TrayStartMode.Window)]
    [InlineData(new[] { "tray" }, true, false, TrayStartMode.Hidden)]
    [InlineData(new[] { "tray" }, false, false, TrayStartMode.Hidden)]
    public void ResolveStartMode_routes_store_primary_launch_to_settings_window_and_preserves_standalone_open(
        string[] args, bool isStorePackage, bool launchedAtSignIn, TrayStartMode expected)
    {
        var checkedSignIn = false;
        var mode = Program.ResolveStartMode(args, isStorePackage, () =>
        {
            checkedSignIn = true;
            return launchedAtSignIn;
        });
        Assert.Equal(expected, mode);
        Assert.Equal(args.Length == 0 && isStorePackage, checkedSignIn);
    }

    [Fact]
    public void Start_menu_and_taskbar_launch_requests_route_settings_and_explorer_cleanly()
    {
        var root = Path.Combine(TestIsolation.Root, "launch-routing", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        VaultProfile? lockedVault = null;
        VaultProfile? unlockedVault = null;
        try
        {
            var lockedFolder = Path.Combine(root, "locked");
            var unlockedFolder = Path.Combine(root, "unlocked");
            Directory.CreateDirectory(lockedFolder);
            Directory.CreateDirectory(Path.Combine(unlockedFolder, "写真"));
            var lockedLoc = VaultStorage.GoogleDrivePrefix + "route-locked-" + Guid.NewGuid().ToString("N");
            var unlockedLoc = VaultStorage.GoogleDrivePrefix + "route-unlocked-" + Guid.NewGuid().ToString("N");
            DriveBackendFactory.RegisterForTesting(lockedLoc, () => new LocalFolderPassthroughBackend(lockedFolder));
            DriveBackendFactory.RegisterForTesting(unlockedLoc, () => new LocalFolderPassthroughBackend(unlockedFolder));
            lockedVault = new VaultProfile
            {
                Name = "LockedVault",
                EncryptedFolder = lockedLoc,
                DrivePath = "/My Drive/PlainDrive/LockedVault",
                ExplorerSync = true,
                Disconnected = true,
                SyncFolder = Path.Combine(root, "explorer", "LockedVault")
            };
            unlockedVault = new VaultProfile
            {
                Name = "UnlockedVault",
                EncryptedFolder = unlockedLoc,
                DrivePath = "/My Drive/PlainDrive/UnlockedVault",
                ExplorerSync = true,
                SyncFolder = Path.Combine(root, "explorer", "UnlockedVault")
            };

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Loc.SetForTesting(Loc.Source);
                    AppSettings.PathForTesting.Value = Path.Combine(root, "settings.json");
                    new AppSettings { Vaults = [lockedVault, unlockedVault] }.Save();
                    GoogleAccount.SignedInForTesting.Value = "owner@example.com";
                    GoogleAuth.ClientFileForTesting.Value = Path.Combine(root, "no-google-client.json");
                    DriveSpace.SetForTesting((2L << 40, 100L << 30));
                    NativeUnlock.SuspendForAccount([lockedVault], default);
                    NativeUnlock.Connect(unlockedVault);
                    Dialogs.ShowForTesting = _ => { };

                    var window = new CryptDriveWindow(_ => null, () => []) { ShowActivated = false, ShowInTaskbar = false };
                    var shownExplorers = new List<VaultExplorerWindow>();
                    window.ShowExplorerForTesting = explorer =>
                    {
                        shownExplorers.Add(explorer);
                        explorer.ShowActivated = false;
                        explorer.ShowInTaskbar = false;
                        explorer.Show();
                    };
                    var showWindowCalls = 0;
                    Action showWindow = () => showWindowCalls++;

                    static void PumpUntil(Func<bool> done)
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(15);
                        while (!done() && DateTime.UtcNow < deadline)
                            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                        Assert.True(done(), "condition did not settle in time");
                    }

                    try
                    {
                        // 1. "settings" routes to ShowWindow (main/settings window), never Explorer.
                        StoreLicense.LicensedForTesting.Value = false;
                        TrayApplication.HandleRequest(["settings"], window, showWindow);
                        Assert.Equal(1, showWindowCalls);
                        Assert.Empty(window.ExplorerWindows);

                        // 2. Unlicensed plain "explore" opens VaultExplorerWindow on DemoVault.VaultId.
                        TrayApplication.HandleRequest(["explore"], window, showWindow);
                        var demoExplorer = Assert.Single(window.ExplorerWindows);
                        Assert.Single(shownExplorers);
                        Assert.Equal(DemoVault.VaultId, demoExplorer.LocationForTesting.FsId);
                        Assert.Single(demoExplorer.PanesForTesting);
                        Assert.False(window.IsVisible);

                        // Re-clicking plain "explore" while minimized restores and activates without opening a duplicate tab.
                        demoExplorer.WindowState = WindowState.Minimized;
                        TrayApplication.HandleRequest(["explore"], window, showWindow);
                        Assert.Same(demoExplorer, Assert.Single(window.ExplorerWindows));
                        Assert.Single(shownExplorers);
                        Assert.Equal(WindowState.Normal, demoExplorer.WindowState);
                        Assert.Single(demoExplorer.PanesForTesting);

                        // 3. Unlicensed explicit "explore <VaultName>" still redirects to Page.Vaults.
                        TrayApplication.HandleRequest(["explore", "UnlockedVault"], window, showWindow);
                        Assert.True(window.IsVisible);
                        Assert.Equal(CryptDriveWindow.Page.Vaults, window.CurrentPageForTesting);
                        Assert.Same(demoExplorer, Assert.Single(window.ExplorerWindows));
                        Assert.Equal(DemoVault.VaultId, demoExplorer.LocationForTesting.FsId);

                        demoExplorer.Close();
                        Assert.Empty(window.ExplorerWindows);

                        // 4. Licensed plain "explore" opens VaultToOpen (the unlocked vault) when no Explorer is open.
                        StoreLicense.LicensedForTesting.Value = true;
                        TrayApplication.HandleRequest(["explore"], window, showWindow);
                        var licensedExplorer = Assert.Single(window.ExplorerWindows);
                        Assert.Equal(2, shownExplorers.Count);
                        Assert.Equal(unlockedVault.Id, licensedExplorer.LocationForTesting.FsId);
                        PumpUntil(() => licensedExplorer.RowsForTesting.Count > 0);

                        // Navigate into a subfolder, minimize, then re-invoke plain "explore":
                        // restores & activates WITHOUT clobbering the subfolder or spawning an extra root tab.
                        var nav = licensedExplorer.NavigateForTesting(new ExplorerLocation(unlockedVault.Id, "写真"));
                        PumpUntil(() => nav.IsCompleted);
                        nav.GetAwaiter().GetResult();
                        Assert.Equal(new ExplorerLocation(unlockedVault.Id, "写真"), licensedExplorer.LocationForTesting);
                        licensedExplorer.WindowState = WindowState.Minimized;

                        TrayApplication.HandleRequest(["explore"], window, showWindow);
                        Assert.Same(licensedExplorer, Assert.Single(window.ExplorerWindows));
                        Assert.Equal(2, shownExplorers.Count);
                        Assert.Equal(WindowState.Normal, licensedExplorer.WindowState);
                        Assert.Single(licensedExplorer.PanesForTesting);
                        Assert.Equal(new ExplorerLocation(unlockedVault.Id, "写真"), licensedExplorer.LocationForTesting);

                        // "settings" while licensed also routes to ShowWindow, never opening another Explorer window or tab.
                        TrayApplication.HandleRequest(["settings"], window, showWindow);
                        Assert.Equal(2, showWindowCalls);
                        Assert.Single(licensedExplorer.PanesForTesting);
                    }
                    finally
                    {
                        foreach (var explorer in window.ExplorerWindows.ToList()) explorer.Close();
                        window.AllowClose = true;
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                        StoreLicense.LicensedForTesting.Value = null;
                        AppSettings.PathForTesting.Value = null;
                        GoogleAccount.SignedInForTesting.Value = null;
                        GoogleAuth.ClientFileForTesting.Value = null;
                        DriveSpace.SetForTesting(null);
                        Dialogs.ShowForTesting = null;
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            if (unlockedVault is not null) NativeUnlock.Forget(unlockedVault);
            if (lockedVault is not null) NativeUnlock.Forget(lockedVault);
            DemoVault.LockAndCleanUpOnLicense();
            NativeUnlock.ResetForTesting();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void ShouldWaitForInitialOnlineLicense_returns_true_when_queued_ipc_requests_depend_on_license()
    {
        Assert.False(TrayApplication.ShouldWaitForInitialOnlineLicense(TrayStartMode.Hidden, null, 0, [["settings"]]));
        Assert.False(TrayApplication.ShouldWaitForInitialOnlineLicense(TrayStartMode.Hidden, null, 0, [["reload"]]));
        Assert.True(TrayApplication.ShouldWaitForInitialOnlineLicense(TrayStartMode.Hidden, null, 0, [["settings"], ["explore"]]));
        Assert.True(TrayApplication.ShouldWaitForInitialOnlineLicense(TrayStartMode.Hidden, null, 0, [["explore", "vault-1"]]));
        Assert.True(TrayApplication.ShouldWaitForInitialOnlineLicense(TrayStartMode.Hidden, null, 0, [["add-vault"]]));
    }

    [Fact]
    public async Task StartAsync_pre_reset_local_continuation_does_not_schedule_stale_online_check()
    {
        using var localStarted = new ManualResetEventSlim();
        using var releaseLocal = new ManualResetEventSlim();
        var onlineCalls = 0;
        try
        {
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            var startTask = StoreLicense.StartAsync(
                ownedInLocalCache: () =>
                {
                    localStarted.Set();
                    releaseLocal.Wait();
                    return false;
                },
                ownedInStore: () =>
                {
                    Interlocked.Increment(ref onlineCalls);
                    return true;
                });

            Assert.True(localStarted.Wait(TimeSpan.FromSeconds(10)));
            StoreLicense.ResetForTesting(LicenseState.Unlicensed);
            releaseLocal.Set();
            await startTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, onlineCalls);
            Assert.True(StoreLicense.InitialOnlineCheck.IsCompleted);
            Assert.Equal(LicenseState.Unlicensed, StoreLicense.Current);
        }
        finally
        {
            releaseLocal.Set();
            StoreLicense.ResetForTesting();
        }
    }

    [Fact]
    public void Late_online_license_replaces_startup_demo_explorer_with_licensed_explorer_unless_closed_by_user()
    {
        var root = Path.Combine(TestIsolation.Root, "late-license-demo-upgrade", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        VaultProfile? unlockedVault = null;
        try
        {
            var unlockedFolder = Path.Combine(root, "unlocked");
            Directory.CreateDirectory(unlockedFolder);
            var unlockedLoc = VaultStorage.GoogleDrivePrefix + "late-upgrade-" + Guid.NewGuid().ToString("N");
            DriveBackendFactory.RegisterForTesting(unlockedLoc, () => new LocalFolderPassthroughBackend(unlockedFolder));
            unlockedVault = new VaultProfile
            {
                Name = "UnlockedVault",
                EncryptedFolder = unlockedLoc,
                DrivePath = "/My Drive/PlainDrive/UnlockedVault",
                ExplorerSync = true,
                SyncFolder = Path.Combine(root, "explorer", "UnlockedVault")
            };

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Loc.SetForTesting(Loc.Source);
                    AppSettings.PathForTesting.Value = Path.Combine(root, "settings.json");
                    new AppSettings { Vaults = [unlockedVault] }.Save();
                    GoogleAccount.SignedInForTesting.Value = "owner@example.com";
                    GoogleAuth.ClientFileForTesting.Value = Path.Combine(root, "no-google-client.json");
                    DriveSpace.SetForTesting((2L << 40, 100L << 30));
                    NativeUnlock.Connect(unlockedVault);
                    Dialogs.ShowForTesting = _ => { };
                    StoreLicense.LicensedForTesting.Value = null;
                    StoreLicense.ResetForTesting(LicenseState.Unlicensed);

                    var window = new CryptDriveWindow(_ => null, () => []) { ShowActivated = false, ShowInTaskbar = false };
                    window.ShowExplorerForTesting = explorer =>
                    {
                        explorer.ShowActivated = false;
                        explorer.ShowInTaskbar = false;
                        explorer.Show();
                    };

                    static void Pump(Dispatcher dispatcher)
                    {
                        var frame = new DispatcherFrame();
                        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                    }

                    try
                    {
                        // 1. Startup plain "explore" while initial online check is pending opens Demo Explorer and flags upgrade.
                        TrayApplication.HandleRequest(["explore"], window, () => { }, initialOnlinePending: true);
                        var demoExplorer = Assert.Single(window.ExplorerWindows);
                        Assert.Equal(DemoVault.VaultId, demoExplorer.LocationForTesting.FsId);
                        Assert.True(window.UpgradeDemoExplorerOnInitialLicense);

                        // Late online license succeeds -> Demo Explorer closes and licensed Explorer opens on UnlockedVault.
                        StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                        Pump(window.Dispatcher);

                        var licensedExplorer = Assert.Single(window.ExplorerWindows);
                        Assert.NotSame(demoExplorer, licensedExplorer);
                        Assert.Equal(unlockedVault.Id, licensedExplorer.LocationForTesting.FsId);
                        Assert.False(window.UpgradeDemoExplorerOnInitialLicense);

                        licensedExplorer.Close();
                        Assert.Empty(window.ExplorerWindows);

                        // 2. If user manually closes Demo Explorer while still unlicensed, late online license must NOT reopen Explorer.
                        StoreLicense.ResetForTesting(LicenseState.Unlicensed);
                        TrayApplication.HandleRequest(["explore"], window, () => { }, initialOnlinePending: true);
                        var closedByUserDemo = Assert.Single(window.ExplorerWindows);
                        Assert.Equal(DemoVault.VaultId, closedByUserDemo.LocationForTesting.FsId);
                        Assert.True(window.UpgradeDemoExplorerOnInitialLicense);

                        closedByUserDemo.Close();
                        Assert.Empty(window.ExplorerWindows);
                        Assert.False(window.UpgradeDemoExplorerOnInitialLicense);

                        StoreLicense.ApplyPurchase(PurchaseOutcome.Purchased, 0);
                        Pump(window.Dispatcher);
                        Assert.Empty(window.ExplorerWindows);
                    }
                    finally
                    {
                        foreach (var explorer in window.ExplorerWindows.ToList()) explorer.Close();
                        window.AllowClose = true;
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                        StoreLicense.LicensedForTesting.Value = null;
                        StoreLicense.ResetForTesting();
                        AppSettings.PathForTesting.Value = null;
                        GoogleAccount.SignedInForTesting.Value = null;
                        GoogleAuth.ClientFileForTesting.Value = null;
                        DriveSpace.SetForTesting(null);
                        Dialogs.ShowForTesting = null;
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            if (unlockedVault is not null) NativeUnlock.Forget(unlockedVault);
            DemoVault.LockAndCleanUpOnLicense();
            NativeUnlock.ResetForTesting();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void WinRt_null_com_pointers_throw_COMException_instead_of_crashing()
    {
        Assert.Throws<COMException>(() => WinRt.CallForPointer(0, WinRt.FirstMethod, "NullCall"));
        Assert.Throws<COMException>(() => WinRt.CallForInt32(0, WinRt.FirstMethod, "NullInt32"));
        Assert.Throws<COMException>(() => WinRt.WaitForPointer(0, TimeSpan.FromSeconds(1), CancellationToken.None, "NullOp"));
        Assert.Throws<COMException>(() => WinRt.WaitForPointerWithProgress(0, TimeSpan.FromSeconds(1), CancellationToken.None, "NullProgressOp"));
        Assert.Throws<COMException>(() => WinRt.WaitForInt32(0, TimeSpan.FromSeconds(1), CancellationToken.None, "NullOp"));
    }

    [Fact]
    public void StorePackageUpdater_WinRt_IIDs_and_vtable_slots_match_Windows_SDK_10_0_26100_0()
    {
        Assert.Equal(unchecked((int)0x80073D02), StorePackageUpdater.Abi.ErrorPackagesInUse);
        Assert.Equal(new Guid("ac98b6be-f4fd-4912-babd-5035e5e8bcab"), StorePackageUpdater.Abi.StoreContextInterface);
        Assert.Equal(WinRt.FirstMethod + 17, StorePackageUpdater.Abi.ContextGetAppAndOptionalStorePackageUpdatesAsync);
        Assert.Equal(WinRt.FirstMethod + 18, StorePackageUpdater.Abi.ContextRequestDownloadStorePackageUpdatesAsync);
        Assert.Equal(WinRt.FirstMethod + 19, StorePackageUpdater.Abi.ContextRequestDownloadAndInstallStorePackageUpdatesAsync);

        // IStoreContext3 {e26226ca-1a01-4730-85a6-ecc896e4ae38}
        Assert.Equal(new Guid("e26226ca-1a01-4730-85a6-ecc896e4ae38"), StorePackageUpdater.Abi.StoreContext3Interface);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.Context3CanSilentlyDownloadStorePackageUpdates);
        Assert.Equal(WinRt.FirstMethod + 1, StorePackageUpdater.Abi.Context3TrySilentDownloadStorePackageUpdatesAsync);
        Assert.Equal(WinRt.FirstMethod + 2, StorePackageUpdater.Abi.Context3TrySilentDownloadAndInstallStorePackageUpdatesAsync);

        // IAsyncOperationProgressHandler<StorePackageUpdateResult*, StorePackageUpdateStatus>
        Assert.Equal(new Guid("961260f1-7352-5edf-9666-1f9a0a8ee477"), StorePackageUpdater.Abi.StorePackageUpdateProgressHandler);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.AsyncOperationWithProgressPutProgress);
        Assert.Equal(6, WinRt.AsyncOperationWithProgressPutProgress);

        // IAsyncOperationWithProgress<TResult, TProgress>: GetResults is slot 10 (FirstMethod + 4), NOT slot 8!
        Assert.Equal(10, StorePackageUpdater.Abi.AsyncOperationWithProgressGetResults);
        Assert.Equal(WinRt.FirstMethod + 4, WinRt.AsyncOperationWithProgressGetResults);

        Assert.Equal(new Guid("971c3ea6-4388-5a38-ae13-4929b6d6d780"), StorePackageUpdater.Abi.StorePackageUpdateVectorView);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.VectorViewGetAt);
        Assert.Equal(WinRt.FirstMethod + 1, StorePackageUpdater.Abi.VectorViewSize);
        Assert.Equal(new Guid("6b076c51-849e-5ec5-aed5-9b0585591902"), StorePackageUpdater.Abi.StorePackageUpdateIterable);
        Assert.Equal(new Guid("140fa150-3cbf-4a35-b91f-48271c31b072"), StorePackageUpdater.Abi.StorePackageUpdateInterface);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.StorePackageUpdatePackage);
        Assert.Equal(new Guid("e79142ed-61f9-4893-b4fe-cf191603af7b"), StorePackageUpdater.Abi.StorePackageUpdateResultInterface);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.StorePackageUpdateResultOverallState);

        Assert.Equal(new Guid("a18c9696-e65b-4634-ba21-5e63eb7244a7"), StorePackageUpdater.Abi.PackageCatalogStatics);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.PackageCatalogStaticsOpenForCurrentPackage);
        Assert.Equal(new Guid("230a3751-9de3-4445-be74-91fb325abefe"), StorePackageUpdater.Abi.PackageCatalogInterface);
        Assert.Equal(WinRt.FirstMethod + 4, StorePackageUpdater.Abi.PackageCatalogPackageUpdatingAdd);
        Assert.Equal(new Guid("c23e15f6-c618-522a-82ab-4fab36665ce5"), StorePackageUpdater.Abi.PackageUpdatingHandler);
        Assert.Equal(new Guid("cd7b4228-fd74-443e-b114-23e677b0e86f"), StorePackageUpdater.Abi.PackageUpdatingEventArgsInterface);
        Assert.Equal(WinRt.FirstMethod + 2, StorePackageUpdater.Abi.PackageUpdatingArgsTargetPackage);
        Assert.Equal(WinRt.FirstMethod + 4, StorePackageUpdater.Abi.PackageUpdatingArgsIsComplete);
        Assert.Equal(WinRt.FirstMethod + 5, StorePackageUpdater.Abi.PackageUpdatingArgsErrorCode);
        Assert.Equal(new Guid("163c792f-bd75-413c-bf23-b1fe7b95d825"), StorePackageUpdater.Abi.PackageInterface);
        Assert.Equal(WinRt.FirstMethod, StorePackageUpdater.Abi.PackageId);
        Assert.Equal(new Guid("1adb665e-37c7-4790-9980-dd7ae74e8bb2"), StorePackageUpdater.Abi.PackageIdInterface);
        Assert.Equal(WinRt.FirstMethod + 1, StorePackageUpdater.Abi.PackageIdVersion);

        Assert.Equal(StorePackageUpdateOutcome.Completed, StorePackageUpdater.MapUpdateState(3));
        Assert.Equal(StorePackageUpdateOutcome.Canceled, StorePackageUpdater.MapUpdateState(4));
        Assert.Equal(StorePackageUpdateOutcome.Error, StorePackageUpdater.MapUpdateState(5));
        Assert.Equal(StorePackageUpdateOutcome.Error, StorePackageUpdater.MapUpdateState(8));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComQi(nint self, ref Guid iid, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ComRef(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComGetInt32(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComGetBool(nint self, out byte value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComGetPtr(nint self, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComGetUInt64(nint self, out ulong value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComEventInvoke(nint self, nint sender, nint args);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ComProgressInvoke(nint self, nint asyncInfo, StorePackageUpdater.StorePackageUpdateStatusAbi status);

    private sealed class FakeComObject : IDisposable
    {
        private readonly List<Delegate> _pinned = [];
        private readonly nint _vtable;
        public nint Ptr { get; }

        public FakeComObject(int slotCount, Dictionary<int, Delegate> slots)
        {
            _vtable = Marshal.AllocHGlobal(slotCount * nint.Size);
            for (var i = 0; i < slotCount; i++) Marshal.WriteIntPtr(_vtable, i * nint.Size, 0);
            foreach (var (slot, del) in slots)
            {
                _pinned.Add(del);
                Marshal.WriteIntPtr(_vtable, slot * nint.Size, Marshal.GetFunctionPointerForDelegate(del));
            }
            Ptr = Marshal.AllocHGlobal(nint.Size);
            Marshal.WriteIntPtr(Ptr, _vtable);
        }

        public void Dispose()
        {
            Marshal.FreeHGlobal(Ptr);
            Marshal.FreeHGlobal(_vtable);
        }
    }

    [Fact]
    public void WinRt_WaitForPointerWithProgress_reads_GetResults_from_slot_10_not_slot_8()
    {
        var slot8Called = false;
        var slot10Called = false;
        var expectedResult = new IntPtr(0x123456);
        var releasedOp = 0;
        var releasedInfo = 0;

        using var fakeInfo = new FakeComObject(10, new Dictionary<int, Delegate>
        {
            [2] = (ComRef)(_ => (uint)++releasedInfo),
            [WinRt.FirstMethod + 1] = (ComGetInt32)((nint _, out int status) => { status = 1; return 0; }) // Completed
        });

        using var fakeOp = new FakeComObject(11, new Dictionary<int, Delegate>
        {
            [0] = (ComQi)((nint _, ref Guid iid, out nint result) =>
            {
                if (iid == WinRt.IAsyncInfo) { result = fakeInfo.Ptr; return 0; }
                result = 0;
                return unchecked((int)0x80004002);
            }),
            [2] = (ComRef)(_ => (uint)++releasedOp),
            [WinRt.FirstMethod + 2] = (ComGetPtr)((nint _, out nint value) => { slot8Called = true; value = 0; return unchecked((int)0x8000FFFF); }),
            [WinRt.FirstMethod + 4] = (ComGetPtr)((nint _, out nint value) => { slot10Called = true; value = expectedResult; return 0; })
        });

        var result = WinRt.WaitForPointerWithProgress(fakeOp.Ptr, TimeSpan.FromSeconds(5), CancellationToken.None, "FakeProgressOp");
        Assert.Equal(expectedResult, result);
        Assert.False(slot8Called);
        Assert.True(slot10Called);
        Assert.Equal(1, releasedInfo);
        Assert.Equal(1, releasedOp);
    }

    [Fact]
    public void PackageUpdating_event_handler_catches_0x80073D02_and_extracts_newer_target_version()
    {
        StorePackageUpdater.ResetForTesting();
        try
        {
            var blockedVersions = new List<string?>();
            Action<string?> onBlocked = v => blockedVersions.Add(v);
            StorePackageUpdater.ExternalUpdateBlocked += onBlocked;
            try
            {
                // Pack PackageVersion { Major = 9, Minor = 2, Build = 5, Revision = 0 }.
                ulong packedVersion = 9UL | (2UL << 16) | (5UL << 32);
                var isComplete = false;
                var errorCode = 0;

                using var fakePkgId = new FakeComObject(10, new Dictionary<int, Delegate>
                {
                    [2] = (ComRef)(_ => 0u),
                    [StorePackageUpdater.Abi.PackageIdVersion] = (ComGetUInt64)((nint _, out ulong v) => { v = packedVersion; return 0; })
                });
                using var fakePkg = new FakeComObject(10, new Dictionary<int, Delegate>
                {
                    [2] = (ComRef)(_ => 0u),
                    [StorePackageUpdater.Abi.PackageId] = (ComGetPtr)((nint _, out nint id) => { id = fakePkgId.Ptr; return 0; })
                });
                using var fakeArgs = new FakeComObject(12, new Dictionary<int, Delegate>
                {
                    [StorePackageUpdater.Abi.PackageUpdatingArgsTargetPackage] = (ComGetPtr)((nint _, out nint pkg) => { pkg = fakePkg.Ptr; return 0; }),
                    [StorePackageUpdater.Abi.PackageUpdatingArgsIsComplete] = (ComGetBool)((nint _, out byte c) => { c = (byte)(isComplete ? 1 : 0); return 0; }),
                    [StorePackageUpdater.Abi.PackageUpdatingArgsErrorCode] = (ComGetInt32)((nint _, out int hr) => { hr = errorCode; return 0; })
                });

                var handler = WinRtEventHandler.Create(StorePackageUpdater.Abi.PackageUpdatingHandler, (_, args) => StorePackageUpdater.HandlePackageUpdatingArgs(args));
                try
                {
                    var invoke = Method<ComEventInvoke>(handler, 3);

                    // Not complete yet -> ignored.
                    Assert.Equal(0, invoke(handler, 0, fakeArgs.Ptr));
                    Assert.False(StorePackageUpdater.HasPendingUpdate);
                    Assert.Empty(blockedVersions);

                    // Complete with S_OK (not 0x80073D02) -> ignored.
                    isComplete = true;
                    errorCode = 0;
                    Assert.Equal(0, invoke(handler, 0, fakeArgs.Ptr));
                    Assert.False(StorePackageUpdater.HasPendingUpdate);
                    Assert.Empty(blockedVersions);

                    // Complete with 0x80073D02 (ERROR_PACKAGES_IN_USE) -> sets HasPendingUpdate + version and notifies!
                    errorCode = StorePackageUpdater.Abi.ErrorPackagesInUse;
                    Assert.Equal(0, invoke(handler, 0, fakeArgs.Ptr));
                    Assert.True(StorePackageUpdater.HasPendingUpdate);
                    Assert.Equal("9.2.5", StorePackageUpdater.PendingVersion);
                    Assert.Equal(["9.2.5"], blockedVersions);
                }
                finally
                {
                    WinRt.Release(handler);
                }
            }
            finally
            {
                StorePackageUpdater.ExternalUpdateBlocked -= onBlocked;
            }
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public void Restart_command_line_selection_and_sanitization_never_leak_secrets()
    {
        // Background session -> "tray" (drives reconnect automatically after restart).
        Assert.Equal("tray", StorePackageUpdater.ResolveRestartCommandLine(mainWindowVisible: false, openExplorerCount: 0));
        // Visible main window -> "gui".
        Assert.Equal("gui", StorePackageUpdater.ResolveRestartCommandLine(mainWindowVisible: true, openExplorerCount: 0));
        // Open Explorer window -> "gui".
        Assert.Equal("gui", StorePackageUpdater.ResolveRestartCommandLine(mainWindowVisible: false, openExplorerCount: 1));

        // Strict allow-list: arbitrary strings, tokens, or drive IDs can NEVER reach RegisterApplicationRestart.
        var registered = new List<(string Args, uint Flags)>();
        StorePackageUpdater.RegisterRestartForTesting = (args, flags) => registered.Add((args, flags));
        try
        {
            StorePackageUpdater.RegisterForUpdateRestart("gui");
            StorePackageUpdater.RegisterForUpdateRestart("tray");
            StorePackageUpdater.RegisterForUpdateRestart("super-secret-oauth-token-12345");
            StorePackageUpdater.RegisterForUpdateRestart("gui --token=secret");

            Assert.Equal(
                [("gui", 3u), ("tray", 3u), ("tray", 3u), ("tray", 3u)],
                registered);
            Assert.All(registered, entry => Assert.True(entry.Args is "gui" or "tray"));
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public async Task Silent_startup_update_check_notifies_once_when_available_and_stays_silent_when_up_to_date_or_offline()
    {
        StorePackageUpdater.ResetForTesting();
        MsixPackage.KindForTesting.Value = PackageKind.Store;
        try
        {
            StorePackageUpdater.StartupCheckDelay = TimeSpan.Zero;
            var notifications = new List<string?>();

            // 1. Offline / failed -> stays completely silent, HasPendingUpdate remains false.
            StorePackageUpdater.CheckUpdatesForTesting = _ => Task.FromResult(new StoreUpdateCheckResult(false, 0, Failed: true));
            await StorePackageUpdater.RunSilentStartupCheckAsync(v => notifications.Add(v), CancellationToken.None);
            Assert.False(StorePackageUpdater.HasPendingUpdate);
            Assert.Empty(notifications);

            // 2. Up to date -> stays completely silent.
            StorePackageUpdater.CheckUpdatesForTesting = _ => Task.FromResult(new StoreUpdateCheckResult(false, 0));
            await StorePackageUpdater.RunSilentStartupCheckAsync(v => notifications.Add(v), CancellationToken.None);
            Assert.False(StorePackageUpdater.HasPendingUpdate);
            Assert.Empty(notifications);

            // 3. Update available -> sets HasPendingUpdate = true and notifies once per session.
            StorePackageUpdater.CheckUpdatesForTesting = _ => Task.FromResult(new StoreUpdateCheckResult(true, 1, "9.3.0"));
            await StorePackageUpdater.RunSilentStartupCheckAsync(v => notifications.Add(v), CancellationToken.None);
            Assert.True(StorePackageUpdater.HasPendingUpdate);
            Assert.Equal("9.3.0", StorePackageUpdater.PendingVersion);
            Assert.Equal(["9.3.0"], notifications);

            // 4. Subsequent silent startup check does NOT re-query or show a duplicate balloon.
            var calledAgain = false;
            StorePackageUpdater.CheckUpdatesForTesting = _ => { calledAgain = true; return Task.FromResult(new StoreUpdateCheckResult(true, 1, "9.3.0")); };
            await StorePackageUpdater.RunSilentStartupCheckAsync(v => notifications.Add(v), CancellationToken.None);
            Assert.False(calledAgain);
            Assert.Single(notifications);

            // 5. Non-Store package skips completely.
            StorePackageUpdater.ResetForTesting();
            StorePackageUpdater.StartupCheckDelay = TimeSpan.Zero;
            MsixPackage.KindForTesting.Value = PackageKind.None;
            var nonStoreCalled = false;
            StorePackageUpdater.CheckUpdatesForTesting = _ => { nonStoreCalled = true; return Task.FromResult(new StoreUpdateCheckResult(true, 1, "9.3.0")); };
            await StorePackageUpdater.RunSilentStartupCheckAsync(v => notifications.Add(v), CancellationToken.None);
            Assert.False(nonStoreCalled);
        }
        finally
        {
            MsixPackage.KindForTesting.Value = null;
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public void Store_pre_update_safety_gate_blocks_transfers_and_open_files_and_flips_Updates_card_on_0x80073D02()
    {
        var root = Path.Combine(TestIsolation.Root, "store-upd-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        VaultProfile? drive = null;
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            var driveDir = Path.Combine(root, "plain-drive");
            Directory.CreateDirectory(driveDir);
            drive = new VaultProfile { Id = "d-plain", Name = "MyDrive", EncryptedFolder = driveDir, SyncFolder = "", ExplorerSync = false };

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    Loc.SetForTesting(Loc.Source);
                    MsixPackage.KindForTesting.Value = PackageKind.Store;
                    StoreLicense.LicensedForTesting.Value = true;
                    AppSettings.PathForTesting.Value = settingsPath;
                    StorePackageUpdater.ResetForTesting();
                    new AppSettings { Vaults = [drive] }.Save();
                    NativeUnlock.Connect(drive);
                    Assert.True(NativeUnlock.IsConnected(drive));

                    var registeredRestarts = new List<(string Args, uint Flags)>();
                    var appliedArgs = new List<string>();
                    StorePackageUpdater.RegisterRestartForTesting = (args, flags) => registeredRestarts.Add((args, flags));
                    StorePackageUpdater.ApplyUpdatesForTesting = (_, restartArgs, _) =>
                    {
                        appliedArgs.Add(restartArgs);
                        return Task.FromResult(StorePackageUpdateOutcome.Completed);
                    };

                    var shownDialogs = new List<(string Title, string Body)>();
                    var confirmAnswer = false;
                    Dialogs.ShowForTesting = dlg =>
                    {
                        var texts = new List<string>();
                        static void Collect(object? node, List<string> dst)
                        {
                            if (node is System.Windows.Controls.TextBlock tb && !string.IsNullOrEmpty(tb.Text)) dst.Add(tb.Text);
                            if (node is DependencyObject d)
                            {
                                foreach (var child in LogicalTreeHelper.GetChildren(d))
                                    Collect(child, dst);
                            }
                        }
                        Collect(dlg.Content, texts);
                        shownDialogs.Add((dlg.Title, string.Join("\n", texts)));
                        if (confirmAnswer)
                        {
                            static System.Windows.Controls.Button? FindConfirmOk(object? node)
                            {
                                if (node is System.Windows.Controls.Button b
                                    && System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "ConfirmOkButton")
                                    return b;
                                if (node is DependencyObject d)
                                {
                                    foreach (var child in LogicalTreeHelper.GetChildren(d))
                                        if (FindConfirmOk(child) is { } found) return found;
                                }
                                return null;
                            }
                            var okBtn = FindConfirmOk(dlg.Content);
                            if (okBtn is not null)
                            {
                                okBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                                return;
                            }
                        }
                        dlg.Close();
                    };

                    var window = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000 };
                    try
                    {
                        static void Pump()
                        {
                            var frame = new DispatcherFrame();
                            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                            Dispatcher.PushFrame(frame);
                        }

                        static T RunAsyncOnSta<T>(Task<T> task)
                        {
                            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
                            Assert.True(task.IsCompleted);
                            return task.GetAwaiter().GetResult();
                        }

                        // 1. Before external 0x80073D02: StoreUpdateCard shows "更新を確認" (StoreCheckUpdateButton).
                        var pageBefore = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.NotNull(FindByAutomationId(pageBefore, "StoreCheckUpdateButton"));
                        Assert.Null(FindByAutomationId(pageBefore, "StoreInstallUpdateButton"));

                        // 2. External 0x80073D02 event flips StoreUpdateCard to "更新して再起動" (StoreInstallUpdateButton) + pending caption!
                        StorePackageUpdater.SimulateExternalUpdateBlockedForTesting("9.9.9");
                        Pump();
                        var pageAfter = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Null(FindByAutomationId(pageAfter, "StoreCheckUpdateButton"));
                        Assert.NotNull(FindByAutomationId(pageAfter, "StoreInstallUpdateButton"));
                        var pendingStatus = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(pageAfter, "StoreUpdatePendingStatus"));
                        Assert.Contains("9.9.9", pendingStatus.Text);

                        // Balloon click routing opens Page.Updates when pending update balloon is active.
                        Assert.True(TrayApplication.ShouldOpenUpdatesPageOnBalloonClick(pendingUpdateBalloonActive: true, hasPendingUpdate: true));
                        Assert.False(TrayApplication.ShouldOpenUpdatesPageOnBalloonClick(pendingUpdateBalloonActive: false, hasPendingUpdate: true));
                        Assert.False(TrayApplication.ShouldOpenUpdatesPageOnBalloonClick(pendingUpdateBalloonActive: true, hasPendingUpdate: false));

                        // 3. Active transfer blocks TryInstallStoreUpdateAsync inline (zero modal popups) BEFORE Store API call.
                        var transferGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var job = window.Queue.Enqueue(new TransferJob("Upload", "", async (_, ct) => await transferGate.Task.WaitAsync(ct)));
                        Pump();
                        shownDialogs.Clear();
                        Assert.False(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Empty(shownDialogs);
                        var blockedTransferPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        var blockedTransferHeadline = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(blockedTransferPage, "StoreUpdateStatusHeadline"));
                        Assert.Equal("転送中のため更新できません", blockedTransferHeadline.Text);
                        Assert.Empty(appliedArgs);
                        transferGate.TrySetResult();
                        while (!job.Finished.IsCompleted) { Pump(); Thread.Sleep(10); }

                        // 4. Open file in a connected drive blocks TryInstallStoreUpdateAsync inline (zero modal popups).
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = _ => (drive, new FileInUseInfo(Path.Combine(driveDir, "notes.docx"), "notes.docx", "Word"));
                        shownDialogs.Clear();
                        Assert.False(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Empty(shownDialogs);
                        var blockedFilePage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        var blockedFileHeadline = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(blockedFilePage, "StoreUpdateStatusHeadline"));
                        var blockedFileSub = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(blockedFilePage, "StoreUpdateSubStatus"));
                        Assert.Equal("ファイルが使用中です", blockedFileHeadline.Text);
                        Assert.Contains("notes.docx", blockedFileSub.Text);
                        Assert.Empty(appliedArgs);
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = null;

                        // 5. Idle + hidden window -> installs directly without redundant confirmation popup & registers "tray".
                        shownDialogs.Clear();
                        confirmAnswer = false;
                        Assert.True(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Empty(shownDialogs);
                        Assert.Equal(["tray"], appliedArgs);
                        Assert.Equal([("tray", 3u)], registeredRestarts);
                        Assert.Equal(AppUpdater.CurrentVersion, AppSettings.Load().InAppUpdateFromVersion);

                        // 6. Idle + visible window -> registers "gui" with zero modal popups.
                        window.Show();
                        Pump();
                        shownDialogs.Clear();
                        appliedArgs.Clear();
                        registeredRestarts.Clear();
                        StorePackageUpdater.SimulateExternalUpdateBlockedForTesting();
                        Pump();
                        Assert.True(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Empty(shownDialogs);
                        Assert.Equal(["gui"], appliedArgs);
                        Assert.Equal([("gui", 3u)], registeredRestarts);
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = null;
                        Dialogs.ShowForTesting = null;
                        StorePackageUpdater.ResetForTesting();
                        MsixPackage.KindForTesting.Value = null;
                        StoreLicense.LicensedForTesting.Value = null;
                        AppSettings.PathForTesting.Value = null;
                        Loc.SetForTesting(Loc.Source);
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            if (drive is not null) NativeUnlock.Forget(drive);
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Stale_CheckForUpdatesAsync_does_not_erase_newer_0x80073D02_pending_update()
    {
        StorePackageUpdater.ResetForTesting();
        try
        {
            var staleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStale = new TaskCompletionSource<StoreUpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            StorePackageUpdater.CheckUpdatesForTesting = _ =>
            {
                staleStarted.TrySetResult();
                return releaseStale.Task;
            };

            // Start an older check that will eventually return (Available: false, Count: 0).
            var staleCheck = StorePackageUpdater.CheckForUpdatesAsync();
            await staleStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Authoritative 0x80073D02 event arrives while the older check is still in flight.
            StorePackageUpdater.SimulateExternalUpdateBlockedForTesting("9.2.5");
            Assert.True(StorePackageUpdater.HasPendingUpdate);
            Assert.Equal("9.2.5", StorePackageUpdater.PendingVersion);

            // Older check finishes with (false, 0) -> MUST NOT erase the newer 0x80073D02 pending state.
            releaseStale.SetResult(new StoreUpdateCheckResult(false, 0));
            var staleResult = await staleCheck.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(staleResult.Available);
            Assert.True(StorePackageUpdater.HasPendingUpdate);
            Assert.Equal("9.2.5", StorePackageUpdater.PendingVersion);

            // A brand-new check started AFTER 0x80073D02 has a higher ticket and CAN update state.
            StorePackageUpdater.CheckUpdatesForTesting = _ => Task.FromResult(new StoreUpdateCheckResult(false, 0));
            await StorePackageUpdater.CheckForUpdatesAsync();
            Assert.False(StorePackageUpdater.HasPendingUpdate);
            Assert.Null(StorePackageUpdater.PendingVersion);
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Theory]
    [InlineData(StorePackageUpdateOutcome.Canceled)]
    [InlineData(StorePackageUpdateOutcome.Error)]
    [InlineData(StorePackageUpdateOutcome.NoUpdates)]
    public async Task Non_completed_install_outcome_restores_RegisterApplicationRestart_back_to_tray(StorePackageUpdateOutcome outcome)
    {
        StorePackageUpdater.ResetForTesting();
        try
        {
            var registered = new List<(string Args, uint Flags)>();
            StorePackageUpdater.RegisterRestartForTesting = (args, flags) => registered.Add((args, flags));
            StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) => Task.FromResult(outcome);

            var actual = await StorePackageUpdater.DownloadAndInstallUpdatesAsync(new IntPtr(1), "gui");
            Assert.Equal(outcome, actual);
            Assert.False(StorePackageUpdater.ApplyingUpdate);
            Assert.Equal([("gui", 3u), ("tray", 3u)], registered);
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public async Task Thrown_install_exception_restores_RegisterApplicationRestart_back_to_tray_and_Completed_keeps_gui()
    {
        StorePackageUpdater.ResetForTesting();
        try
        {
            var registered = new List<(string Args, uint Flags)>();
            StorePackageUpdater.RegisterRestartForTesting = (args, flags) => registered.Add((args, flags));
            StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) => Task.FromException<StorePackageUpdateOutcome>(new InvalidOperationException("boom"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => StorePackageUpdater.DownloadAndInstallUpdatesAsync(new IntPtr(1), "gui"));
            Assert.False(StorePackageUpdater.ApplyingUpdate);
            Assert.Equal([("gui", 3u), ("tray", 3u)], registered);

            // Completed keeps "gui" without resetting back to "tray".
            registered.Clear();
            StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) => Task.FromResult(StorePackageUpdateOutcome.Completed);
            Assert.Equal(StorePackageUpdateOutcome.Completed, await StorePackageUpdater.DownloadAndInstallUpdatesAsync(new IntPtr(1), "gui"));
            Assert.Equal([("gui", 3u)], registered);
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public void Two_phase_download_runs_before_install_and_aborts_on_post_download_or_post_scan_transfer_or_open_file()
    {
        var root = Path.Combine(TestIsolation.Root, "store-twophase-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        VaultProfile? drive = null;
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            var driveDir = Path.Combine(root, "plain-drive-2");
            Directory.CreateDirectory(driveDir);
            drive = new VaultProfile { Id = "d-plain-2", Name = "MyDrive2", EncryptedFolder = driveDir, SyncFolder = "", ExplorerSync = false };

            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    Loc.SetForTesting(Loc.Source);
                    MsixPackage.KindForTesting.Value = PackageKind.Store;
                    StoreLicense.LicensedForTesting.Value = true;
                    AppSettings.PathForTesting.Value = settingsPath;
                    StorePackageUpdater.ResetForTesting();
                    new AppSettings { Vaults = [drive] }.Save();
                    NativeUnlock.Connect(drive);

                    var shownDialogs = new List<(string Title, string Body)>();
                    Dialogs.ShowForTesting = dlg =>
                    {
                        var texts = new List<string>();
                        static void Collect(object? node, List<string> dst)
                        {
                            if (node is System.Windows.Controls.TextBlock tb && !string.IsNullOrEmpty(tb.Text)) dst.Add(tb.Text);
                            if (node is DependencyObject d)
                            {
                                foreach (var child in LogicalTreeHelper.GetChildren(d))
                                    Collect(child, dst);
                            }
                        }
                        Collect(dlg.Content, texts);
                        shownDialogs.Add((dlg.Title, string.Join("\n", texts)));
                        static System.Windows.Controls.Button? FindConfirmOk(object? node)
                        {
                            if (node is System.Windows.Controls.Button b
                                && System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "ConfirmOkButton")
                                return b;
                            if (node is DependencyObject d)
                            {
                                foreach (var child in LogicalTreeHelper.GetChildren(d))
                                    if (FindConfirmOk(child) is { } found) return found;
                            }
                            return null;
                        }
                        var okBtn = FindConfirmOk(dlg.Content);
                        if (okBtn is not null)
                        {
                            okBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            return;
                        }
                        dlg.Close();
                    };

                    var window = new CryptDriveWindow(_ => null, () => []) { AllowClose = true };
                    try
                    {
                        static void Pump()
                        {
                            var frame = new DispatcherFrame();
                            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                            Dispatcher.PushFrame(frame);
                        }

                        static T RunAsyncOnSta<T>(Task<T> task)
                        {
                            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
                            Assert.True(task.IsCompleted);
                            return task.GetAwaiter().GetResult();
                        }

                        var phases = new List<string>();
                        var registeredRestarts = new List<(string Args, uint Flags)>();
                        StorePackageUpdater.RegisterRestartForTesting = (args, flags) => registeredRestarts.Add((args, flags));

                        // 1. Download-first ordering with ApplyingUpdate == false during Phase 1.
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = _ => null;
                        StorePackageUpdater.DownloadOnlyForTesting = (_, _) =>
                        {
                            Assert.False(StorePackageUpdater.ApplyingUpdate);
                            phases.Add("download");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };
                        StorePackageUpdater.ApplyUpdatesForTesting = (_, restartArgs, _) =>
                        {
                            phases.Add("install:" + restartArgs);
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };

                        Assert.True(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Equal(["download", "install:tray"], phases);
                        Assert.Empty(shownDialogs);

                        // 2. Transfer started DURING DownloadUpdatesOnlyAsync aborts BEFORE DownloadAndInstallUpdatesAsync (inline banner, zero popups).
                        phases.Clear();
                        shownDialogs.Clear();
                        var postDownloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        TransferJob? postDownloadJob = null;
                        StorePackageUpdater.DownloadOnlyForTesting = (_, _) =>
                        {
                            phases.Add("download");
                            postDownloadJob = window.Queue.Enqueue(new TransferJob("PostDownloadUpload", "", async (_, ct) => await postDownloadGate.Task.WaitAsync(ct)));
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };
                        StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) =>
                        {
                            phases.Add("install");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };

                        Assert.False(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Equal(["download"], phases);
                        Assert.Empty(shownDialogs);
                        var postDownloadPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Equal("転送中のため更新できません", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(postDownloadPage, "StoreUpdateStatusHeadline")).Text);
                        postDownloadGate.TrySetResult();
                        while (postDownloadJob is not null && !postDownloadJob.Finished.IsCompleted) { Pump(); Thread.Sleep(10); }

                        // 3. Transfer started DURING the post-download findFilesInUse scan aborts BEFORE DownloadAndInstallUpdatesAsync (inline banner, zero popups).
                        phases.Clear();
                        shownDialogs.Clear();
                        var postScanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        TransferJob? postScanJob = null;
                        var postScanCount = 0;
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = _ =>
                        {
                            if (Interlocked.Increment(ref postScanCount) == 2)
                            {
                                window.Dispatcher.Invoke(() =>
                                {
                                    postScanJob = window.Queue.Enqueue(new TransferJob("PostScanUpload", "", async (_, ct) => await postScanGate.Task.WaitAsync(ct)));
                                });
                            }
                            return null;
                        };
                        StorePackageUpdater.DownloadOnlyForTesting = (_, _) =>
                        {
                            phases.Add("download");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };
                        StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) =>
                        {
                            phases.Add("install");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };

                        Assert.False(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Equal(["download"], phases);
                        Assert.Empty(shownDialogs);
                        var postScanPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Equal("転送中のため更新できません", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(postScanPage, "StoreUpdateStatusHeadline")).Text);
                        postScanGate.TrySetResult();
                        while (postScanJob is not null && !postScanJob.Finished.IsCompleted) { Pump(); Thread.Sleep(10); }

                        // 4. File opened DURING DownloadUpdatesOnlyAsync aborts BEFORE DownloadAndInstallUpdatesAsync (inline banner, zero popups).
                        phases.Clear();
                        shownDialogs.Clear();
                        var fileScanCount = 0;
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = _ =>
                            Interlocked.Increment(ref fileScanCount) == 2
                                ? (drive, new FileInUseInfo(Path.Combine(driveDir, "editing.xlsx"), "editing.xlsx", "Excel"))
                                : null;
                        StorePackageUpdater.DownloadOnlyForTesting = (_, _) =>
                        {
                            phases.Add("download");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };
                        StorePackageUpdater.ApplyUpdatesForTesting = (_, _, _) =>
                        {
                            phases.Add("install");
                            return Task.FromResult(StorePackageUpdateOutcome.Completed);
                        };

                        Assert.False(RunAsyncOnSta(window.TryInstallStoreUpdateAsync()));
                        Assert.Equal(["download"], phases);
                        Assert.Empty(shownDialogs);
                        var postFilePage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Equal("ファイルが使用中です", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(postFilePage, "StoreUpdateStatusHeadline")).Text);
                        Assert.Contains("editing.xlsx", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(postFilePage, "StoreUpdateSubStatus")).Text);
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                        CryptDriveWindow.FindFilesInUseForUpdateTesting = null;
                        Dialogs.ShowForTesting = null;
                        StorePackageUpdater.ResetForTesting();
                        MsixPackage.KindForTesting.Value = null;
                        StoreLicense.LicensedForTesting.Value = null;
                        AppSettings.PathForTesting.Value = null;
                        Loc.SetForTesting(Loc.Source);
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            if (drive is not null) NativeUnlock.Forget(drive);
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void StorePackageUpdateProgressHandler_ABI_invoke_updates_DownloadProgressPercent()
    {
        StorePackageUpdater.ResetForTesting();
        try
        {
            var handler = StorePackageUpdater.CreateProgressHandler(
                status => StorePackageUpdater.SetDownloadProgress(StorePackageUpdater.ProgressPercentFromStatus(status)));
            try
            {
                // Verify QI responds to IUnknown, IAgileObject, and IAsyncOperationProgressHandler IID.
                foreach (var iid in new[] { WinRt.IUnknown, WinRt.IAgileObject, StorePackageUpdater.Abi.StorePackageUpdateProgressHandler })
                {
                    Assert.Equal(0, Marshal.QueryInterface(handler, in iid, out var same));
                    Assert.Equal(handler, same);
                    Assert.Equal(1, Marshal.Release(same));
                }

                // Invoke vtable slot 3 with a 48-byte StorePackageUpdateStatusAbi struct passed by value (Win64 stdcall ABI).
                Assert.Equal(48, Marshal.SizeOf<StorePackageUpdater.StorePackageUpdateStatusAbi>());
                var invoke = Method<ComProgressInvoke>(handler, 3);
                var status = new StorePackageUpdater.StorePackageUpdateStatusAbi
                {
                    PackageFamilyName = 0,
                    PackageDownloadSizeInBytes = 100_000,
                    PackageBytesDownloaded = 64_000,
                    PackageDownloadProgress = 0.64,
                    TotalDownloadProgress = 0.64,
                    PackageUpdateState = 2
                };
                Assert.Equal(0, invoke(handler, 0, status));
                Assert.Equal(64, StorePackageUpdater.DownloadProgressPercent);
            }
            finally
            {
                Assert.Equal(0, Marshal.Release(handler));
            }
        }
        finally
        {
            StorePackageUpdater.ResetForTesting();
        }
    }

    [Fact]
    public void StoreUpdateCard_keeps_zero_pixel_button_position_across_all_update_states()
    {
        var root = Path.Combine(TestIsolation.Root, "store-layout-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    Loc.SetForTesting(Loc.Source);
                    MsixPackage.KindForTesting.Value = PackageKind.Store;
                    StoreLicense.LicensedForTesting.Value = true;
                    AppSettings.PathForTesting.Value = settingsPath;
                    StorePackageUpdater.ResetForTesting();
                    new AppSettings().Save();

                    var window = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000 };
                    try
                    {
                        (double PrimaryY, double StoreBtnY, System.Windows.Controls.Border Card) MeasureState(string expectedPrimaryId)
                        {
                            var page = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                            page.Measure(new Size(page.Width, double.PositiveInfinity));
                            page.Arrange(new Rect(0, 0, page.Width, page.DesiredSize.Height));
                            page.UpdateLayout();

                            var card = Assert.IsType<System.Windows.Controls.Border>(FindByAutomationId(page, "StoreUpdateCard"));
                            var primary = Assert.IsType<System.Windows.Controls.Button>(FindByAutomationId(card, expectedPrimaryId));
                            var storeBtn = Assert.IsType<System.Windows.Controls.Button>(FindByAutomationId(card, "OpenMicrosoftStoreButton"));
                            return (primary.TranslatePoint(new Point(0, 0), card).Y, storeBtn.TranslatePoint(new Point(0, 0), card).Y, card);
                        }

                        // 1. DefaultIdle
                        window.SetUpdateUiState(default);
                        var baseline = MeasureState("StoreCheckUpdateButton");
                        var idleBar = Assert.IsType<System.Windows.Controls.ProgressBar>(FindByAutomationId(baseline.Card, "StoreUpdateProgressBar"));
                        Assert.Equal(Visibility.Hidden, idleBar.Visibility);

                        // 2. Checking (spinner + visible progress bar)
                        window.SetUpdateUiState(new CryptDriveWindow.StoreUpdateUiState(CryptDriveWindow.StoreUpdatePhase.Checking));
                        var checking = MeasureState("StoreCheckUpdateButton");
                        Assert.NotNull(FindByAutomationId(checking.Card, "StoreUpdateSpinner"));
                        var checkingBar = Assert.IsType<System.Windows.Controls.ProgressBar>(FindByAutomationId(checking.Card, "StoreUpdateProgressBar"));
                        Assert.Equal(Visibility.Visible, checkingBar.Visibility);
                        Assert.True(checkingBar.IsIndeterminate);
                        Assert.True(Math.Abs(checking.PrimaryY - baseline.PrimaryY) < 0.5, $"Checking primary Y shifted: {checking.PrimaryY} vs {baseline.PrimaryY}");
                        Assert.True(Math.Abs(checking.StoreBtnY - baseline.StoreBtnY) < 0.5, $"Checking store Y shifted: {checking.StoreBtnY} vs {baseline.StoreBtnY}");

                        // 3. UpToDate (with LastUpdateCheckedUtc populated)
                        AppSettings.Update(s => s with { LastUpdateCheckedUtc = DateTime.UtcNow.ToString("O") });
                        window.SetUpdateUiState(new CryptDriveWindow.StoreUpdateUiState(CryptDriveWindow.StoreUpdatePhase.Idle, CryptDriveWindow.StoreUpdateNoticeKind.UpToDate));
                        var upToDate = MeasureState("StoreCheckUpdateButton");
                        Assert.Equal("最新の状態です", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(upToDate.Card, "StoreUpdateStatusHeadline")).Text);
                        Assert.Contains("最終確認:", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(upToDate.Card, "StoreUpdateSubStatus")).Text);
                        Assert.Equal(Visibility.Hidden, Assert.IsType<System.Windows.Controls.ProgressBar>(FindByAutomationId(upToDate.Card, "StoreUpdateProgressBar")).Visibility);
                        Assert.True(Math.Abs(upToDate.PrimaryY - baseline.PrimaryY) < 0.5);
                        Assert.True(Math.Abs(upToDate.StoreBtnY - baseline.StoreBtnY) < 0.5);

                        // 4. PendingUpdate (9.9.9)
                        StorePackageUpdater.SimulateExternalUpdateBlockedForTesting("9.9.9");
                        window.SetUpdateUiState(default);
                        var pending = MeasureState("StoreInstallUpdateButton");
                        Assert.Contains("9.9.9", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(pending.Card, "StoreUpdatePendingStatus")).Text);
                        Assert.True(Math.Abs(pending.PrimaryY - baseline.PrimaryY) < 0.5);
                        Assert.True(Math.Abs(pending.StoreBtnY - baseline.StoreBtnY) < 0.5);

                        // 5. Downloading (45%)
                        StorePackageUpdater.SetDownloadProgress(45);
                        window.SetUpdateUiState(new CryptDriveWindow.StoreUpdateUiState(CryptDriveWindow.StoreUpdatePhase.Downloading));
                        var downloading = MeasureState("StoreInstallUpdateButton");
                        Assert.Contains("45%", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(downloading.Card, "StoreUpdateStatusHeadline")).Text);
                        var dlBar = Assert.IsType<System.Windows.Controls.ProgressBar>(FindByAutomationId(downloading.Card, "StoreUpdateProgressBar"));
                        Assert.Equal(Visibility.Visible, dlBar.Visibility);
                        Assert.False(dlBar.IsIndeterminate);
                        Assert.Equal(45.0, dlBar.Value);
                        Assert.True(Math.Abs(downloading.PrimaryY - baseline.PrimaryY) < 0.5);
                        Assert.True(Math.Abs(downloading.StoreBtnY - baseline.StoreBtnY) < 0.5);

                        // 6. BlockedByTransfers
                        StorePackageUpdater.SetDownloadProgress(null);
                        window.SetUpdateUiState(new CryptDriveWindow.StoreUpdateUiState(CryptDriveWindow.StoreUpdatePhase.Idle, CryptDriveWindow.StoreUpdateNoticeKind.BlockedByTransfers));
                        var blocked = MeasureState("StoreInstallUpdateButton");
                        Assert.Equal("転送中のため更新できません", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(blocked.Card, "StoreUpdateStatusHeadline")).Text);
                        Assert.True(Math.Abs(blocked.PrimaryY - baseline.PrimaryY) < 0.5);
                        Assert.True(Math.Abs(blocked.StoreBtnY - baseline.StoreBtnY) < 0.5);

                        // 7. JustUpdated (current version)
                        StorePackageUpdater.ResetForTesting();
                        window.SetUpdateUiState(new CryptDriveWindow.StoreUpdateUiState(CryptDriveWindow.StoreUpdatePhase.Idle, CryptDriveWindow.StoreUpdateNoticeKind.JustUpdated, AppUpdater.CurrentVersion));
                        var justUpdated = MeasureState("StoreCheckUpdateButton");
                        Assert.Equal($"バージョン {AppUpdater.CurrentVersion} に更新しました", Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(justUpdated.Card, "StoreUpdateStatusHeadline")).Text);
                        Assert.True(Math.Abs(justUpdated.PrimaryY - baseline.PrimaryY) < 0.5);
                        Assert.True(Math.Abs(justUpdated.StoreBtnY - baseline.StoreBtnY) < 0.5);
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                        StorePackageUpdater.ResetForTesting();
                        MsixPackage.KindForTesting.Value = null;
                        StoreLicense.LicensedForTesting.Value = null;
                        AppSettings.PathForTesting.Value = null;
                        Loc.SetForTesting(Loc.Source);
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void InAppUpdateFromVersion_opens_Updates_page_with_completion_banner_only_after_in_app_update()
    {
        var root = Path.Combine(TestIsolation.Root, "store-postupd-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    Loc.SetForTesting(Loc.Source);
                    MsixPackage.KindForTesting.Value = PackageKind.Store;
                    StoreLicense.LicensedForTesting.Value = true;
                    AppSettings.PathForTesting.Value = settingsPath;
                    StorePackageUpdater.ResetForTesting();

                    // 1. Persisted InAppUpdateFromVersion older than current -> clears settings, opens Page.Updates, shows completion headline.
                    new AppSettings { InAppUpdateFromVersion = "1.1.11" }.Save();
                    var updatedWindow = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false, ShowInTaskbar = false };
                    try
                    {
                        Assert.Equal("", AppSettings.Load().InAppUpdateFromVersion);
                        Assert.Equal(CryptDriveWindow.Page.Updates, updatedWindow.CurrentPageForTesting);
                        var page = updatedWindow.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        var headline = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(page, "StoreUpdateStatusHeadline"));
                        Assert.Equal($"バージョン {AppUpdater.CurrentVersion} に更新しました", headline.Text);
                    }
                    finally
                    {
                        updatedWindow.Close();
                    }

                    // 2. Empty InAppUpdateFromVersion (automatic background Store update) -> stays on Page.Vaults and does NOT show completion headline.
                    new AppSettings { InAppUpdateFromVersion = "" }.Save();
                    var normalWindow = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false, ShowInTaskbar = false };
                    try
                    {
                        Assert.Equal(CryptDriveWindow.Page.Vaults, normalWindow.CurrentPageForTesting);
                        var page = normalWindow.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        var headline = Assert.IsType<System.Windows.Controls.TextBlock>(FindByAutomationId(page, "StoreUpdateStatusHeadline"));
                        Assert.DoesNotContain("に更新しました", headline.Text);
                    }
                    finally
                    {
                        normalWindow.Close();
                    }

                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
                catch (Exception ex) { error = ex; }
                finally
                {
                    StorePackageUpdater.ResetForTesting();
                    MsixPackage.KindForTesting.Value = null;
                    StoreLicense.LicensedForTesting.Value = null;
                    AppSettings.PathForTesting.Value = null;
                    Loc.SetForTesting(Loc.Source);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

#if !STORE_BUILD
    [Fact]
    public void StoreUpdatePreviewToggle_enables_update_controls_on_non_store_builds_and_resets_when_turned_off()
    {
        var root = Path.Combine(TestIsolation.Root, "store-preview-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var settingsPath = Path.Combine(root, "settings.json");
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                    Loc.SetForTesting(Loc.Source);
                    MsixPackage.KindForTesting.Value = PackageKind.None;
                    StoreLicense.LicensedForTesting.Value = true;
                    AppSettings.PathForTesting.Value = settingsPath;
                    StorePackageUpdater.ResetForTesting();
                    new AppSettings().Save();

                    var window = new CryptDriveWindow(_ => null, () => []) { AllowClose = true, ShowActivated = false, ShowInTaskbar = false };
                    try
                    {
                        // Default OFF on non-Store build: no StoreCheckUpdateButton, preview toggle exists and is OFF.
                        var offPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Null(FindByAutomationId(offPage, "StoreCheckUpdateButton"));
                        var toggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(FindByAutomationId(offPage, "StoreUpdatePreviewToggle"));
                        Assert.False(toggle.IsChecked == true);

                        // Toggle ON -> exposes StoreCheckUpdateButton and scenario buttons.
                        toggle.IsChecked = true;
                        var onPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.NotNull(FindByAutomationId(onPage, "StoreCheckUpdateButton"));
                        Assert.NotNull(FindByAutomationId(onPage, "StoreUpdatePreviewUpToDateButton"));
                        Assert.NotNull(FindByAutomationId(onPage, "StoreUpdatePreviewFullFlowButton"));
                        var toggleOn = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(FindByAutomationId(onPage, "StoreUpdatePreviewToggle"));
                        Assert.True(toggleOn.IsChecked == true);

                        // Toggle OFF -> resets cleanly and hides StoreCheckUpdateButton.
                        toggleOn.IsChecked = false;
                        var resetPage = window.BuildPageForTesting(CryptDriveWindow.Page.Updates, CryptDriveWindow.DefaultWidth);
                        Assert.Null(FindByAutomationId(resetPage, "StoreCheckUpdateButton"));
                        Assert.Null(FindByAutomationId(resetPage, "StoreUpdatePreviewUpToDateButton"));
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                    }
                }
                catch (Exception ex) { error = ex; }
                finally
                {
                    StorePackageUpdater.ResetForTesting();
                    MsixPackage.KindForTesting.Value = null;
                    StoreLicense.LicensedForTesting.Value = null;
                    AppSettings.PathForTesting.Value = null;
                    Loc.SetForTesting(Loc.Source);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
#endif

    [Fact]
    public void PackageStartupTask_and_WinRt_HString_roundtrip_and_unpackaged_fallbacks()
    {
        Assert.Equal(5, Enum.GetValues<StartupTaskState>().Length);
        Assert.False(PackageStartupTask.LaunchedAtSignIn());
        Assert.Null(PackageStartupTask.State);

        using (new WinRt.ComScope())
        {
            var hs = WinRt.HString("PlainDrive-WinRT-Roundtrip");
            Assert.Equal("PlainDrive-WinRT-Roundtrip", WinRt.TakeString(hs));
            Assert.Equal("", WinRt.TakeString(0));
        }
    }

    private static DependencyObject? FindByAutomationId(DependencyObject root, string automationId)
    {
        if (System.Windows.Automation.AutomationProperties.GetAutomationId(root) == automationId) return root;
        if (root is System.Windows.Controls.Panel panel)
        {
            foreach (UIElement child in panel.Children)
                if (FindByAutomationId(child, automationId) is { } found) return found;
        }
        else if (root is System.Windows.Controls.Decorator decorator && decorator.Child is not null)
        {
            return FindByAutomationId(decorator.Child, automationId);
        }
        else if (root is System.Windows.Controls.ContentControl cc && cc.Content is DependencyObject contentObj)
        {
            return FindByAutomationId(contentObj, automationId);
        }
        return null;
    }
}
