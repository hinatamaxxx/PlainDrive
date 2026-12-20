using CryptDrive.Localization;
using CryptDrive.Google;
using CryptDrive.Vault;
using CryptDrive.Windows;
using Microsoft.Win32;
using Xunit;

namespace CryptDrive.Tests;

/// <summary>
/// The user's own Google client, the vaults' locations, and the cleanup of what earlier versions put in Explorer's
/// right-click menu.
/// </summary>
[Collection(LanguageCollection.Name)]
public sealed class EditionAndAccountTests : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "edition-" + Guid.NewGuid().ToString("N"));

    public EditionAndAccountTests()
    {
        Directory.CreateDirectory(_root);
        Loc.SetForTesting(Loc.Source);
    }

    // ---------------------------------------------------------------- the user's own Google client

    [Fact]
    public void A_desktop_clients_json_is_taken_and_a_web_clients_is_refused_with_what_to_do()
    {
        var (id, secret, project) = GoogleAuth.ReadClientJson("""{"installed":{"client_id":" id-1 ","client_secret":"s","project_id":"p"}}""");
        Assert.Equal(("id-1", "s", "p"), (id, secret, project));
        var web = Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("""{"web":{"client_id":"a","client_secret":"b"}}"""));
        Assert.Contains("デスクトップ アプリ", web.Message);
        Assert.Contains("ウェブ アプリケーション", web.Message);
        Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("""{"type":"service_account"}"""));
        Assert.Throws<InvalidOperationException>(() => GoogleAuth.ReadClientJson("not json"));
    }

    [Fact]
    public void Registering_a_client_keeps_it_for_the_sign_in()
    {
        var file = Path.Combine(_root, "google-client.json");
        GoogleAuth.ClientFileForTesting.Value = file;
        try
        {
            Assert.False(GoogleAuth.HasClient);
            GoogleAuth.RegisterClient("client-id", "client-secret", "my-project");
            Assert.True(GoogleAuth.HasClient);
            Assert.Equal("my-project", GoogleAuth.ClientProject);
            Assert.Equal(("client-id", "client-secret", "my-project"), GoogleAuth.ReadClientJson(File.ReadAllText(file)));
            Assert.Throws<ArgumentException>(() => GoogleAuth.RegisterClient(" ", "x", null));
        }
        finally { GoogleAuth.ClientFileForTesting.Value = null; }
    }

    // ---------------------------------------------------------------- where vaults are

    [Theory]
    [InlineData("googledrive:1AbC_x-9", "googledrive", null, "1AbC_x-9")]
    [InlineData("googledrive:work@example.com:1AbC", "googledrive", "work@example.com", "1AbC")]
    [InlineData(@"C:\vaults\one", "", null, @"C:\vaults\one")]
    [InlineData("memory:3", "memory", null, "3")] // (a cloud this build has no provider for: kept whole, final audit T1-13)
    [InlineData("onedrive:abc", "onedrive", null, "abc")] // (no OneDrive provider in this build: an unsupported location, never a folder of this PC)
    public void A_location_names_its_cloud_its_account_and_its_folder(string location, string scheme, string? account, string folder)
    {
        var parsed = VaultLocation.Parse(location);
        Assert.Equal((scheme, account, folder), (parsed.Scheme, parsed.Account, parsed.Folder));
        Assert.Equal(location, parsed.ToString());
        Assert.Equal(scheme == GoogleDriveProvider.SchemeName, VaultStorage.IsGoogleDrive(location));
    }

    [Fact]
    public void A_provider_added_later_opens_its_own_locations()
    {
        var provider = new TestProvider();
        CloudProviders.Register(provider);
        var location = "testcloud:account-1:folder-9";
        Assert.True(VaultStorage.IsCloud(location));
        Assert.Equal("Test Cloud", VaultStorage.ProviderName(location));
        var storage = VaultStorage.Open(location);
        Assert.Same(storage, VaultStorage.Open(location));
        Assert.Equal(new VaultLocation("testcloud", "account-1", "folder-9"), provider.Opened);
    }

    private sealed class TestProvider : ICloudStorageProvider
    {
        public VaultLocation? Opened;
        public string Scheme => "testcloud";
        public string DisplayName => "Test Cloud";
        public bool IsSignedIn(string? account) => true;

        public IVaultStorage Open(VaultLocation location)
        {
            Opened = location;
            return new LocalVaultStorage(Path.Combine(Path.GetTempPath(), "CryptDriveTestCloud"));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
