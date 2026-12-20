using CryptDrive.Windows;
using Xunit;

namespace CryptDrive.Tests;

public sealed class CloudHydrationPolicyTests
{
    [Theory]
    [InlineData(@"C:\Windows\System32\SearchIndexer.exe", null)]
    [InlineData(@"\Device\HarddiskVolume3\Windows\System32\SearchProtocolHost.exe", "\"C:\\Windows\\system32\\SearchProtocolHost.exe\"")]
    [InlineData(@"C:\Windows\System32\searchfilterhost.exe", null)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe", null)]
    [InlineData(@"C:\Program Files\Windows Defender\MpCmdRun.exe", null)]
    [InlineData(@"C:\Windows\System32\prevhost.exe", null)]
    public void BlocksKnownBackgroundIndexersAndScannersOnImplicitHydration(string imagePath, string? commandLine)
    {
        Assert.True(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}")]
    [InlineData(@"\Device\HarddiskVolume3\Windows\System32\dllhost.exe", @"/Processid:{3eb3c877-1f16-487c-9050-104dbcd66683}")]
    [InlineData(@"C:\Windows\System32\DLLHOST.EXE", @"/Processid:{9AA2F32D-362A-42D9-9328-24A483E2CCC3}")]
    public void BlocksDllHostThumbnailAndPropertyHostsOnImplicitHydration(string imagePath, string commandLine)
    {
        Assert.True(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\dllhost.exe", null)]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{00000000-0000-0000-0000-000000000000}")]
    [InlineData(@"C:\Windows\System32\notepad.exe", null)]
    [InlineData(@"C:\Program Files\VideoLAN\VLC\vlc.exe", null)]
    [InlineData(@"C:\Windows\explorer.exe", null)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", null)]
    [InlineData("UNKNOWN", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void AllowsNormalApplicationsAndUnknownProcesses(string? imagePath, string? commandLine)
    {
        Assert.False(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: false));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\SearchIndexer.exe", null)]
    [InlineData(@"C:\Windows\System32\dllhost.exe", @"/Processid:{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe", null)]
    public void NeverBlocksExplicitHydrationRequests(string imagePath, string? commandLine)
    {
        Assert.False(CloudHydrationPolicy.ShouldBlockImplicitHydration(imagePath, commandLine, isExplicitHydration: true));
    }
}
