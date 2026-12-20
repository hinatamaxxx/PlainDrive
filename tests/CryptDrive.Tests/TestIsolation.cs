using System.Runtime.CompilerServices;
using CryptDrive.Crypto;

namespace CryptDrive.Tests;

/// <summary>
/// Set once when the tests start: the vault keys any test remembers go to files in a folder of the tests' own (each test
/// that wants its own sets <see cref="VaultKeys.RememberedFolderForTesting"/>), never into this PC's Windows Credential
/// Manager or %LOCALAPPDATA%\CryptDrive\keys. Only <see cref="WindowsCredentialsTests"/> writes to the Credential
/// Manager, under a name of its own that it deletes again. The vaults' encrypted search indexes go there too, never
/// into %LOCALAPPDATA%\CryptDrive\vault-index.
/// </summary>
internal static class TestIsolation
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "PlainDriveTests", Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        CryptDrive.Windows.SyncState.Folder = Path.Combine(Root, "sync");
        CryptDrive.Google.GoogleAuth.AllTestsFolder = Path.Combine(Root, "google");
        CryptDrive.Google.GoogleAccountStore.AllTestsFolder = Path.Combine(Root, "google", "google-accounts");
        CryptDrive.Windows.AppIcon.IconFolderForTesting = Path.Combine(Root, "icons");
    }
}
