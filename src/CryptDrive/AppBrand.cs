namespace CryptDrive;

/// <summary>
/// Centralized brand constants for PlainDrive. Changing these values rebrands the app and keeps all paths,
/// kernel objects, credentials, URI schemes, sync roots, and taskbar AUMIDs 100% isolated from CryptDrive.
/// </summary>
internal static class AppBrand
{
    public const string Name = "PlainDrive";
    public const string ExeName = Name + ".exe";
    public const string ProcessName = Name;
    public const string UriScheme = "plaindrive";
    public const string AuthReturnLink = UriScheme + "://auth-complete";
    public const string Publisher = "hinatamaxxx";
    public const string PublisherJapanese = "ひなたMAX@hinatamaxxx";
    public const string SisterName = "CryptDrive";
    public const string SisterAppDataFolderName = "CryptDrive";
    public const string SisterStoreFamilyName = Publisher + ".CryptDrive_5ge8cg72y6bre";
    public const string SiteBaseUrl = "https://hinatamaxxx.github.io/" + Name;
    public const string IdentityName = Publisher + "." + Name;
    public const string StartupTaskId = Name + "Startup";
    public const string StartupLinkName = Name + ".lnk";
    public const string AppDataFolderName = Name;
    public const string DefaultSyncFolderName = Name;
    public const string CloudFolderName = Name;
    public const string TempOpenFolderName = Name + "-open";
    public const string ClipboardItemsFormat = Name + ".DriveItems";
    public const string NormalKernelPrefix = @"Local\" + Name + ".";
    public const string SandboxKernelPrefix = @"Local\" + Name + ".Sandbox.";
    public const string SettingsMutexPrefix = @"Local\" + Name + ".Settings.";
    public const string GoogleAccountsMutexName = @"Local\" + Name + ".GoogleAccounts";
    public const string SyncRootPrefix = Name + "!";
    public const string DriveIconMarker = Name + "Managed";
    public const string SettingsAumid = IdentityName + ".Settings";
    public const string ExplorerAumid = IdentityName + ".Explorer";
    public const string DevSettingsAumid = IdentityName + ".Dev.Settings";
    public const string DevExplorerAumid = IdentityName + ".Dev.Explorer";
    public const int OAuthLoopbackPort = 47821;

    public const string StoreProductId = "9NVXQS885BFS";
    public const string FullLicenseAddOnStoreId = "9NZNNJ04829M";
    public const string StoreWebFallbackUrl = "https://apps.microsoft.com/";

    public const string SandboxDirEnvVar = "PLAINDRIVE_SANDBOX_DIR";
    public const string DevModeEnvVar = "PLAINDRIVE_DEV_MODE";
    public const string ExperimentalEnvVar = "PLAINDRIVE_EXPERIMENTAL";
    public const string LicenseModeEnvVar = "PLAINDRIVE_LICENSE_MODE";
    public const string PackageModeEnvVar = "PLAINDRIVE_PACKAGE_MODE";
    public const string AddonStoreIdEnvVar = "PLAINDRIVE_ADDON_STORE_ID";
}
