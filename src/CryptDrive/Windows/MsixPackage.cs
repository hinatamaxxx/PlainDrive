using System.Runtime.InteropServices;

namespace CryptDrive.Windows;

/// <summary>How this CryptDrive.exe runs, as far as packaging goes.</summary>
public enum PackageKind
{
    /// <summary>No package identity: a build folder, or the Velopack install without its Explorer package.</summary>
    None,
    /// <summary>
    /// The Velopack install (%LOCALAPPDATA%\CryptDriveApp, Update.exe next to <c>current</c>) with a package identity:
    /// the sparse package of versions before 1.0 named that folder as its external location.
    /// </summary>
    Sparse,
    /// <summary>
    /// The full MSIX package Microsoft Store installs (C:\Program Files\WindowsApps\hinatamaxxx.CryptDrive_…): the
    /// whole program is inside the package. Updates come from the Store, the vaults' folders in Explorer
    /// from the package's manifest, starting at sign-in is its startup task, and the license is the Store's.
    /// </summary>
    Store
}

/// <summary>
/// Whether CryptDrive runs from a package, and which (<see cref="PackageKind"/>). Read once: a process keeps its
/// package identity for its whole life. <c>CRYPTDRIVE_PACKAGE_MODE</c> (<c>store</c>, <c>sparse</c>, <c>none</c>)
/// overrides what Windows says, to look at the Store's behavior on a build that is not packaged (the parts that need the
/// package itself, the Store's license and the startup task, then say they are not available).
/// </summary>
public static class MsixPackage
{
    /// <summary>The Store's product identifier for PlainDrive (Partner Center; empty until assigned for PlainDrive).</summary>
    public const string StoreProductId = AppBrand.StoreProductId;
    /// <summary>The Product ID (InAppOfferToken) of the durable full-license add-on in Partner Center.</summary>
    public const string FullLicenseAddOnProductId = "FullLicense";
    /// <summary>Partner Center Store ID of the durable FullLicense add-on for PlainDrive (empty until assigned).</summary>
    public const string FullLicenseAddOnStoreId = AppBrand.FullLicenseAddOnStoreId;
    public static string StoreUrl => string.IsNullOrEmpty(StoreProductId)
        ? AppBrand.StoreWebFallbackUrl
        : "https://apps.microsoft.com/detail/" + StoreProductId;
    public static string StoreProtocolLink => string.IsNullOrEmpty(StoreProductId)
        ? AppBrand.StoreWebFallbackUrl
        : "ms-windows-store://pdp/?productid=" + StoreProductId;
    public const string IdentityName = AppBrand.IdentityName;
    public const string StorePublisher = "CN=D612778E-F531-4093-9220-73D47140D060";
    public const string StorePublisherDisplayName = AppBrand.Publisher;
    public const string StoreFamilyName = IdentityName + "_5ge8cg72y6bre";
    /// <summary>The startup task the Store package declares (its AppxManifest.xml, windows.startupTask).</summary>
    public const string StartupTaskId = AppBrand.StartupTaskId;

    public const string OverrideVariable = AppBrand.PackageModeEnvVar;

    private static readonly Lazy<PackageKind> _identity = new(() =>
    {
        var (fullName, indeterminate) = QueryCurrentFullName();
        if (indeterminate) return PackageKind.Store;
        return Classify(fullName, VelopackRoot is not null, null);
    });

    // (the Store's build or any process with real/indeterminate Store package identity ignores the override, sec-opus §6.2)
    private static readonly Lazy<PackageKind> _kind = new(() =>
        _identity.Value == PackageKind.Store
            ? PackageKind.Store
            : Classify(CurrentFullName(), VelopackRoot is not null, AppUpdater.IsStoreBuild ? null : Environment.GetEnvironmentVariable(OverrideVariable)));

    /// <summary>The CryptDriveApp folder when this copy was installed by Velopack's Setup.exe (Update.exe next to <c>current</c>); null otherwise.</summary>
    public static string? VelopackRoot
    {
        get
        {
            if (Environment.ProcessPath is not { } exe || Path.GetDirectoryName(exe) is not { } current || Path.GetDirectoryName(current) is not { } root) return null;
            return Path.GetFileName(current).Equals("current", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
        }
    }

    /// <summary>For the tests: the kind this flow of the tests sees (null: the process's own).</summary>
    internal static readonly AsyncLocal<PackageKind?> KindForTesting = new();

    public static PackageKind Kind => KindForTesting.Value ?? _kind.Value;

    /// <summary>
    /// Running as the full MSIX package (the Microsoft Store's): no self-update, no sparse package or static verbs, the
    /// startup task instead of the Startup folder's shortcut, Windows' own navigation-pane entries for the vaults.
    /// </summary>
    public static bool IsStorePackage => Kind == PackageKind.Store;

    /// <summary>
    /// Whether this process has the Store's package identity, whatever <see cref="OverrideVariable"/> says (the license
    /// follows the identity: an environment variable never turns the Store's package into an unlicensed full product).
    /// </summary>
    public static bool HasStoreIdentity => KindForTesting.Value is { } testing ? testing == PackageKind.Store : _identity.Value == PackageKind.Store;

    /// <summary>
    /// What a process is, from its package's full name (null: no package identity), whether it runs from the Velopack
    /// install, and the override (null or empty: none; anything not understood is ignored).
    /// </summary>
    internal static PackageKind Classify(string? packageFullName, bool velopackInstall, string? overrideValue)
    {
        switch (overrideValue?.Trim().ToLowerInvariant())
        {
            case "store" or "msix": return PackageKind.Store;
            case "sparse" or "velopack": return PackageKind.Sparse;
            case "none" or "unpackaged": return PackageKind.None;
        }
        if (string.IsNullOrEmpty(packageFullName)) return PackageKind.None;
        // The sparse package's program is the Velopack install's (its external location); any other package that gave
        // CryptDrive.exe an identity holds the program itself.
        return velopackInstall ? PackageKind.Sparse : PackageKind.Store;
    }

    /// <summary>The package full name ("Name_Version_Arch_Resource_PublisherId") of this process; null without one.</summary>
    public static string? CurrentFullName() => QueryCurrentFullName().FullName;

    /// <summary>
    /// Queries <c>GetCurrentPackageFullName</c> distinguishing definite absence (<c>APPMODEL_ERROR_NO_PACKAGE</c>)
    /// from unexpected API errors (<c>Indeterminate = true</c>) so fail-closed licensing never falls through to unpackaged Full.
    /// </summary>
    internal static (string? FullName, bool Indeterminate) QueryCurrentFullName()
    {
        try
        {
            var length = 0;
            var result = GetCurrentPackageFullName(ref length, null);
            if (result == AppModelErrorNoPackage) return (null, false);
            if (result != ErrorInsufficientBuffer || length <= 0) return (null, true);
            var buffer = new char[length];
            result = GetCurrentPackageFullName(ref length, buffer);
            return result == 0 ? (new string(buffer, 0, Math.Max(0, length - 1)), false) : (null, true);
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return (null, false); }
    }

    /// <summary>The package family name ("Name_PublisherId") of this process; null without one.</summary>
    public static string? CurrentFamilyName()
    {
        try
        {
            var length = 0;
            var result = GetCurrentPackageFamilyName(ref length, null);
            if (result == AppModelErrorNoPackage || length == 0) return null;
            var buffer = new char[length];
            result = GetCurrentPackageFamilyName(ref length, buffer);
            return result == 0 ? new string(buffer, 0, Math.Max(0, length - 1)) : null;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    /// <summary>For "status": what the package is.</summary>
    public static string Describe() => Kind switch
    {
        PackageKind.Store => $"Microsoft Store (MSIX{(CurrentFamilyName() is { } family ? $", {family}" : ", overridden")})",
        PackageKind.Sparse => $"Velopack install with the Explorer package ({CurrentFamilyName() ?? "overridden"})",
        _ => VelopackRoot is not null ? "Velopack install (no package identity)" : "not packaged"
    };

    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, [Out] char[]? packageFullName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref int packageFamilyNameLength, [Out] char[]? packageFamilyName);

    /// <summary>
    /// The publisher part of a package family name: the first 8 bytes of the SHA-256 of the publisher (UTF-16) in
    /// Crockford base32 (13 characters), as Windows forms it.
    /// </summary>
    public static string PublisherId(string publisher)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(publisher));
        const string alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
        var bits = new System.Text.StringBuilder(65);
        foreach (var value in hash.Take(8)) bits.Append(Convert.ToString(value, 2).PadLeft(8, '0'));
        bits.Append('0');
        var id = new System.Text.StringBuilder(13);
        for (var index = 0; index < 65; index += 5) id.Append(alphabet[Convert.ToInt32(bits.ToString(index, 5), 2)]);
        return id.ToString();
    }
}

