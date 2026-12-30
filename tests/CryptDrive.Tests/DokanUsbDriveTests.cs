#pragma warning disable WPF0001
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CryptDrive.Crypto;
using CryptDrive.Explorer;
using CryptDrive.Google;
using CryptDrive.Localization;
using CryptDrive.Upload;
using CryptDrive.Vault;
using CryptDrive.Windows;
using DokanNet;
using Xunit;
using DokanFileAccess = DokanNet.FileAccess;

namespace CryptDrive.Tests;

[Collection(LanguageCollection.Name)]
public sealed class DokanUsbDriveTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(TestIsolation.Root, "dokan-usb", Guid.NewGuid().ToString("N"));

    private static uint MaskFor(params char[] letters)
    {
        uint mask = 0;
        foreach (var c in letters)
            mask |= 1u << (char.ToUpperInvariant(c) - 'A');
        return mask;
    }

    private sealed class FakeFileInfo : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache { get; set; }
        public bool PagingIo { get; set; }
        public int ProcessId { get; set; } = Environment.ProcessId;
        public bool SynchronousIo { get; set; } = true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => System.Security.Principal.WindowsIdentity.GetCurrent();
        public bool TryResetTimeout(int milliseconds) => true;
    }

    private (LocalFolderPassthroughBackend Backend, string VaultDir) CreateTestBackend()
    {
        var vaultDir = Path.Combine(_root, "vault-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(vaultDir);
        return (new LocalFolderPassthroughBackend(vaultDir), vaultDir);
    }

    // ---------------------------------------------------------------- 1. Drive-letter picker & VaultProfile equality

    [Fact]
    public void PickFreeDriveLetter_scans_Z_down_to_D_honors_preferred_and_fails_when_full()
    {
        // Auto-pick from Z down to D.
        Assert.Equal('Z', DokanUsbDriveProvider.PickFreeDriveLetter("", MaskFor('C')));
        Assert.Equal('Y', DokanUsbDriveProvider.PickFreeDriveLetter(null, MaskFor('C', 'Z')));
        Assert.Equal('D', DokanUsbDriveProvider.PickFreeDriveLetter("", MaskFor('C', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z')));

        // Honors preferred letter when valid and free (case-insensitive, tolerates trailing ':' or '\').
        Assert.Equal('M', DokanUsbDriveProvider.PickFreeDriveLetter("M", MaskFor('C')));
        Assert.Equal('K', DokanUsbDriveProvider.PickFreeDriveLetter("k:", MaskFor('C')));
        Assert.Equal('P', DokanUsbDriveProvider.PickFreeDriveLetter("p:\\", MaskFor('C')));

        // Falls back to Z..D when preferred is busy or outside D..Z.
        Assert.Equal('Z', DokanUsbDriveProvider.PickFreeDriveLetter("M", MaskFor('C', 'M')));
        Assert.Equal('Z', DokanUsbDriveProvider.PickFreeDriveLetter("C", MaskFor('C')));
        Assert.Equal('Z', DokanUsbDriveProvider.PickFreeDriveLetter("A", 0u));
        Assert.Equal('Z', DokanUsbDriveProvider.PickFreeDriveLetter("invalid", MaskFor('C')));

        // All D..Z occupied -> clean IOException.
        var allOccupied = 0x03FF_FFF8u; // bits 3 ('D') through 25 ('Z')
        var error = Assert.Throws<IOException>(() => DokanUsbDriveProvider.PickFreeDriveLetter("Z", allOccupied));
        Assert.Contains("D:", error.Message);
    }

    [Fact]
    public void Pick_free_drive_letter_excludes_dos_defined_drives_and_handles_insufficient_buffer()
    {
        // ERROR_INSUFFICIENT_BUFFER (122) still indicates a defined DOS drive; ERROR_FILE_NOT_FOUND (2) does not.
        Assert.True(DokanUsbDriveProvider.IsDosDriveDefinedResult(queryResult: 12, lastWin32Error: 0));
        Assert.True(DokanUsbDriveProvider.IsDosDriveDefinedResult(queryResult: 0, lastWin32Error: 122));
        Assert.False(DokanUsbDriveProvider.IsDosDriveDefinedResult(queryResult: 0, lastWin32Error: 2));
        Assert.False(DokanUsbDriveProvider.IsDosDriveDefinedResult(queryResult: 0, lastWin32Error: 0));

        var prev = DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value;
        try
        {
            DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value = c => c is 'Z' or 'Y';
            Assert.True(DokanUsbDriveProvider.IsDosDriveDefined('z'));
            Assert.True(DokanUsbDriveProvider.IsDosDriveDefined('Y'));
            Assert.False(DokanUsbDriveProvider.IsDosDriveDefined('X'));
            Assert.False(DokanUsbDriveProvider.IsDosDriveDefined('1'));

            var mask = DokanUsbDriveProvider.CurrentOccupiedDriveMask();
            Assert.Equal(MaskFor('Z', 'Y'), mask & MaskFor('Z', 'Y'));

            var autoPicked = DokanUsbDriveProvider.PickFreeDriveLetter();
            Assert.NotEqual('Z', autoPicked);
            Assert.NotEqual('Y', autoPicked);

            var preferredFallback = DokanUsbDriveProvider.PickFreeDriveLetter("Z");
            Assert.NotEqual('Z', preferredFallback);
            Assert.NotEqual('Y', preferredFallback);
        }
        finally
        {
            DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value = prev;
        }
    }

    private static DokanException CreateDokanExceptionForTesting(DokanStatus status = DokanStatus.DriveLetterError, string message = "Drive letter busy")
    {
        var ctor = typeof(DokanException).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: [typeof(DokanStatus), typeof(string)],
            modifiers: null);
        Assert.NotNull(ctor);
        return (DokanException)ctor!.Invoke([status, message]);
    }

    [Fact]
    public void MountWithFallback_retries_Z_Y_X_on_DokanException_and_registers_icon_only_after_success()
    {
        var testRegBase = $@"Software\CryptDriveTests\FallbackDrives-{Guid.NewGuid():N}";
        var prevRegBase = DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value;
        DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = testRegBase;
        try
        {
            var reserved = new HashSet<char>();
            var attempts = new List<char>();
            var released = new List<char>();

            var mounted = DokanUsbDriveProvider.MountWithFallbackCore(
                preferredLetter: "Z",
                getOccupiedMask: () => MaskFor('C'),
                reserveLetter: c => Assert.True(reserved.Add(c)),
                releaseLetter: c => { released.Add(c); reserved.Remove(c); },
                mountAction: c =>
                {
                    attempts.Add(c);
                    if (c == 'Z')
                        throw CreateDokanExceptionForTesting(DokanStatus.DriveLetterError, "Z: already taken");
                    if (c == 'Y')
                        throw CreateDokanExceptionForTesting(DokanStatus.MountPointError, "Y: mount point collision");
                });

            Assert.Equal('X', mounted);
            Assert.Equal(['Z', 'Y', 'X'], attempts);
            Assert.Equal(['Z', 'Y'], released);
            Assert.Equal(['X'], reserved.ToArray());

            // Non-collision driver/version errors fail fast on the 1st attempt without retrying other letters or wrapping in IOException.
            foreach (var fatalStatus in new[] { DokanStatus.VersionError, DokanStatus.DriverInstallError })
            {
                var fatalAttempts = new List<char>();
                var fatalReserved = new HashSet<char>();
                var fatalReleased = new List<char>();
                var expectedEx = CreateDokanExceptionForTesting(fatalStatus, $"fatal {fatalStatus}");

                var actualEx = Assert.Throws<DokanException>(() => DokanUsbDriveProvider.MountWithFallbackCore(
                    preferredLetter: "Z",
                    getOccupiedMask: () => MaskFor('C'),
                    reserveLetter: c => Assert.True(fatalReserved.Add(c)),
                    releaseLetter: c => { fatalReleased.Add(c); fatalReserved.Remove(c); },
                    mountAction: c =>
                    {
                        fatalAttempts.Add(c);
                        throw expectedEx;
                    }));

                Assert.Same(expectedEx, actualEx);
                Assert.Equal(fatalStatus, actualEx.ErrorStatus);
                Assert.Equal(['Z'], fatalAttempts);
                Assert.Equal(['Z'], fatalReleased);
                Assert.Empty(fatalReserved);
            }

            // Icon registration happens strictly after MountWithFallbackCore succeeds.
            DokanUsbDriveProvider.RegisterDriveIcon(mounted);
            using (var zKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Z"))
                Assert.Null(zKey);
            using (var yKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Y"))
                Assert.Null(yKey);
            using (var xKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\X"))
            {
                Assert.NotNull(xKey);
                Assert.Equal(1, xKey!.GetValue(AppBrand.DriveIconMarker));
            }

            // Exhausting every free letter rethrows the last DokanException and leaves no reservations.
            var exhaustedReserved = new HashSet<char>();
            var exhaustedError = Assert.Throws<DokanException>(() => DokanUsbDriveProvider.MountWithFallbackCore(
                preferredLetter: "Z",
                getOccupiedMask: () => MaskFor('C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W'),
                reserveLetter: c => exhaustedReserved.Add(c),
                releaseLetter: c => exhaustedReserved.Remove(c),
                mountAction: c => throw CreateDokanExceptionForTesting(DokanStatus.DriveLetterError, $"{c}: busy")));
            Assert.Equal(DokanStatus.DriveLetterError, exhaustedError.ErrorStatus);
            Assert.Empty(exhaustedReserved);

            // Stopping mid-mount aborts retry immediately and releases the attempted letter.
            var stopped = false;
            var stopAttempts = new List<char>();
            var stopReserved = new HashSet<char>();
            Assert.Throws<DokanException>(() => DokanUsbDriveProvider.MountWithFallbackCore(
                preferredLetter: "Z",
                getOccupiedMask: () => MaskFor('C'),
                reserveLetter: c => stopReserved.Add(c),
                releaseLetter: c => stopReserved.Remove(c),
                mountAction: c =>
                {
                    stopAttempts.Add(c);
                    stopped = true;
                    throw CreateDokanExceptionForTesting(DokanStatus.DriveLetterError, "stopped");
                },
                isStopped: () => stopped));
            Assert.Equal(['Z'], stopAttempts);
            Assert.Empty(stopReserved);
        }
        finally
        {
            DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = prevRegBase;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRegBase, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void HasUnsentFiles_ignores_zero_byte_offline_cloud_stub_and_protects_plain_files()
    {
        var folder = Path.Combine(_root, "unsent-stub-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);

        // 0-byte leftover cloud stub with FileAttributes.Offline (ReparsePoint stripped after SyncRoot unregistration) is NOT unsent.
        var stubPath = Path.Combine(folder, "dehydrated-stub.pdf");
        File.WriteAllBytes(stubPath, []);
        File.SetAttributes(stubPath, FileAttributes.Offline);
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, []));

        // A normal 0-byte plain user file (without Offline | RecallOnDataAccess) MUST still count as unsent.
        var emptyPlainPath = Path.Combine(folder, "new-empty-note.txt");
        File.WriteAllBytes(emptyPlainPath, []);
        Assert.True(CloudFilesProvider.HasUnsentFiles(folder, []));
        File.Delete(emptyPlainPath);
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, []));

        // A non-empty file MUST count as unsent even if FileAttributes.Offline is set.
        var nonEmptyOfflinePath = Path.Combine(folder, "nonempty-offline.bin");
        File.WriteAllBytes(nonEmptyOfflinePath, [1, 2, 3, 4]);
        File.SetAttributes(nonEmptyOfflinePath, FileAttributes.Offline);
        Assert.True(CloudFilesProvider.HasUnsentFiles(folder, []));
        File.SetAttributes(nonEmptyOfflinePath, FileAttributes.Normal);
        File.Delete(nonEmptyOfflinePath);
        Assert.False(CloudFilesProvider.HasUnsentFiles(folder, []));

        // A normal non-empty plain file counts as unsent.
        var plainPath = Path.Combine(folder, "draft.txt");
        File.WriteAllText(plainPath, "local unsent edit");
        Assert.True(CloudFilesProvider.HasUnsentFiles(folder, []));
    }

    [Fact]
    public void VaultProfile_equality_tracks_UsbDriveMount_and_UsbDriveLetter()
    {
        var baseProfile = new VaultProfile
        {
            Id = "v1", Name = "Vault", EncryptedFolder = "googledrive:abc", DrivePath = "/My Drive/Vault",
            ExplorerSync = true, SyncFolder = @"C:\Vaults\Vault", UsbDriveMount = false, UsbDriveLetter = ""
        };
        var same = baseProfile with { };
        var mountToggled = baseProfile with { UsbDriveMount = true };
        var letterChanged = mountToggled with { UsbDriveLetter = "M" };

        Assert.Equal(baseProfile, same);
        Assert.Equal(baseProfile.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(baseProfile, mountToggled);
        Assert.NotEqual(mountToggled, letterChanged);
    }

    [Fact]
    public void ApplyDevLaunchFlags_dev_experimental_sets_env_only_in_non_store_dev_build()
    {
        var previousExp = Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar);
        var previousDev = Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(AppBrand.ExperimentalEnvVar, null);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            var devFiltered = Program.ApplyDevLaunchFlags(["gui", "--dev-experimental"], hasStoreIdentity: false, storeBuild: false);
            Assert.Equal(["gui"], devFiltered);
            Assert.Equal("1", Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar));
            Assert.Equal("1", Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            Environment.SetEnvironmentVariable(AppBrand.ExperimentalEnvVar, null);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            var storeIdFiltered = Program.ApplyDevLaunchFlags(["gui", "--dev-experimental"], hasStoreIdentity: true, storeBuild: false);
            Assert.Equal(["gui"], storeIdFiltered);
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar));
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            Environment.SetEnvironmentVariable(AppBrand.ExperimentalEnvVar, null);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            var storeBuildFiltered = Program.ApplyDevLaunchFlags(["gui", "--dev-experimental"], hasStoreIdentity: false, storeBuild: true);
            Assert.Equal(["gui"], storeBuildFiltered);
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.ExperimentalEnvVar));
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppBrand.ExperimentalEnvVar, previousExp);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, previousDev);
        }
    }

    [Fact]
    public void ApplyDevLaunchFlags_dev_sandbox_sets_dev_profile_only_in_non_store_dev_build()
    {
        var previousSandbox = Environment.GetEnvironmentVariable(Program.SandboxDirVariable);
        var previousDev = Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar);
        var expectedDevProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PlainDrive-DevProfile");
        try
        {
            // Store build / Store identity: strips --dev-sandbox and never sets SandboxDirVariable.
            Environment.SetEnvironmentVariable(Program.SandboxDirVariable, null);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);
            Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-sandbox"], hasStoreIdentity: true, storeBuild: false));
            Assert.Null(Environment.GetEnvironmentVariable(Program.SandboxDirVariable));
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-sandbox"], hasStoreIdentity: false, storeBuild: true));
            Assert.Null(Environment.GetEnvironmentVariable(Program.SandboxDirVariable));
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            // Non-Store dev build: strips --dev-sandbox and points SandboxDirVariable to %LOCALAPPDATA%\PlainDrive-DevProfile.
            Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-sandbox"], hasStoreIdentity: false, storeBuild: false));
            Assert.Equal(expectedDevProfile, Environment.GetEnvironmentVariable(Program.SandboxDirVariable));
            Assert.True(Directory.Exists(expectedDevProfile));
            Assert.Equal("1", Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Program.SandboxDirVariable, previousSandbox);
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, previousDev);
        }
    }

    [Fact]
    public async Task Synthetic_volume_icon_files_are_readable_and_exact_findable_without_appearing_in_wildcard_listings()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("hello")))
                await backend.PutFileAsync("hello.txt", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "IconTestVault", cts.Token);

            // 1. Prime root cache; wildcard listings must omit both synthetic files completely.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var wildcardAll, rootInfo));
            Assert.DoesNotContain(wildcardAll, e => e.FileName.Equals("autorun.inf", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(wildcardAll, e => e.FileName.Equals(".plaindrive-volume.ico", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(wildcardAll, e => e.FileName == "hello.txt");

            Assert.Equal(DokanResult.Success, ops.FindFilesWithPattern("\\", "*.*", out var wildcardDot, rootInfo));
            Assert.DoesNotContain(wildcardDot, e => e.FileName.Equals("autorun.inf", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(wildcardDot, e => e.FileName.Equals(".plaindrive-volume.ico", StringComparison.OrdinalIgnoreCase));

            var callsAfterRoot = ops.DirectoryListCalls;
            var expectedAttrs = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
            var expectedAutorun = Encoding.ASCII.GetBytes("[autorun]\r\nicon=.plaindrive-volume.ico,0\r\n");
            var expectedIcon = AppIcon.ReadIconBytes();
            Assert.True(expectedIcon.Length > 22);
            // Valid ICO header: reserved=0x0000, type=0x0001 (icon).
            Assert.Equal(0, expectedIcon[0]);
            Assert.Equal(0, expectedIcon[1]);
            Assert.Equal(1, expectedIcon[2]);
            Assert.Equal(0, expectedIcon[3]);

            // 2. Exact-name FindFilesWithPattern on root returns each synthetic file with expected attributes and length.
            Assert.Equal(DokanResult.Success, ops.FindFilesWithPattern("\\", "AUTORUN.INF", out var autorunMatch, rootInfo));
            var autorunEntry = Assert.Single(autorunMatch);
            Assert.Equal("autorun.inf", autorunEntry.FileName);
            Assert.Equal(expectedAttrs, autorunEntry.Attributes);
            Assert.Equal(expectedAutorun.Length, autorunEntry.Length);

            Assert.Equal(DokanResult.Success, ops.FindFilesWithPattern("\\", ".plaindrive-volume.ico", out var iconMatch, rootInfo));
            var iconEntry = Assert.Single(iconMatch);
            Assert.Equal(".plaindrive-volume.ico", iconEntry.FileName);
            Assert.Equal(expectedAttrs, iconEntry.Attributes);
            Assert.Equal(expectedIcon.Length, iconEntry.Length);

            ops.Cleanup("\\", rootInfo);
            ops.CloseFile("\\", rootInfo);

            // 3. Direct read-only CreateFile + GetFileInformation + ReadFile + Cleanup/CloseFile for both files (0 extra Drive list calls).
            var autorunInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\autorun.inf", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, autorunInfo));
            Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\autorun.inf", out var autorunFileInfo, autorunInfo));
            Assert.Equal(expectedAttrs, autorunFileInfo.Attributes);
            Assert.Equal(expectedAutorun.Length, autorunFileInfo.Length);
            var autorunBuf = new byte[expectedAutorun.Length + 16];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\autorun.inf", autorunBuf, out var autorunRead, 0, autorunInfo));
            Assert.Equal(expectedAutorun.Length, autorunRead);
            Assert.Equal(expectedAutorun, autorunBuf[..autorunRead]);
            // Mutating operations on synthetic handle must be denied.
            Assert.Equal(DokanResult.AccessDenied, ops.WriteFile("\\autorun.inf", [1, 2], out _, 0, autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.DeleteFile("\\autorun.inf", autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.MoveFile("\\autorun.inf", "\\other.inf", replace: false, autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.SetEndOfFile("\\autorun.inf", 0, autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.SetAllocationSize("\\autorun.inf", 0, autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.SetFileAttributes("\\autorun.inf", FileAttributes.Normal, autorunInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.SetFileTime("\\autorun.inf", DateTime.UtcNow, null, null, autorunInfo));
            ops.Cleanup("\\autorun.inf", autorunInfo);
            ops.CloseFile("\\autorun.inf", autorunInfo);

            var iconInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\.plaindrive-volume.ico", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, iconInfo));
            Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\.plaindrive-volume.ico", out var iconFileInfo, iconInfo));
            Assert.Equal(expectedAttrs, iconFileInfo.Attributes);
            Assert.Equal(expectedIcon.Length, iconFileInfo.Length);
            var iconBuf = new byte[expectedIcon.Length];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\.plaindrive-volume.ico", iconBuf, out var iconRead, 0, iconInfo));
            Assert.Equal(expectedIcon.Length, iconRead);
            Assert.Equal(expectedIcon, iconBuf);
            ops.Cleanup("\\.plaindrive-volume.ico", iconInfo);
            ops.CloseFile("\\.plaindrive-volume.ico", iconInfo);

            // 4. Write/create/overwrite/delete-on-close CreateFile returns AccessDenied; CreateNew returns ObjectNameCollision.
            Assert.Equal(NtStatus.ObjectNameCollision, ops.CreateFile("\\autorun.inf", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(DokanResult.AccessDenied, ops.CreateFile("\\autorun.inf", DokanFileAccess.WriteData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(DokanResult.AccessDenied, ops.CreateFile("\\autorun.inf", DokanFileAccess.ReadData, FileShare.Read, FileMode.Create, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(DokanResult.AccessDenied, ops.CreateFile("\\autorun.inf", DokanFileAccess.ReadData, FileShare.Read, FileMode.Truncate, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(DokanResult.AccessDenied, ops.CreateFile("\\autorun.inf", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.DeleteOnClose, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(DokanResult.AccessDenied, ops.CreateFile("\\.plaindrive-volume.ico", DokanFileAccess.Delete, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            Assert.Equal(callsAfterRoot, ops.DirectoryListCalls);

            // 5. Real user file named autorun.inf in root takes precedence over synthetic file.
            var realAutorun = Encoding.UTF8.GetBytes("[autorun]\r\nlabel=MyRealUserAutorun\r\n");
            using (var ms = new MemoryStream(realAutorun))
                await backend.PutFileAsync("autorun.inf", ms);
            ops.InvalidateAllDirectories();

            var realInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\autorun.inf", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, realInfo));
            var realBuf = new byte[realAutorun.Length + 16];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\autorun.inf", realBuf, out var realRead, 0, realInfo));
            Assert.Equal(realAutorun, realBuf[..realRead]);
            ops.Cleanup("\\autorun.inf", realInfo);
            ops.CloseFile("\\autorun.inf", realInfo);
        }
    }

    // ---------------------------------------------------------------- 2. VaultDokanOperations in-memory against real NativeVaultBackend

    [Fact]
    public async Task Operations_cache_fast_reject_read_write_stream_over_16MB_move_and_delete()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var initialBytes = Encoding.UTF8.GetBytes("Hello CryptDrive Virtual USB!");
            using (var ms = new MemoryStream(initialBytes))
                await backend.PutFileAsync("hello.txt", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "My Test Vault", cts.Token);

            // Volume info & disk space.
            Assert.Equal(DokanResult.Success, ops.GetVolumeInformation(out var label, out var features, out var fsName, out var maxComp, new FakeFileInfo()));
            Assert.Equal("My Test Vault", label);
            Assert.Equal(AppBrand.Name, fsName);
            Assert.True(features.HasFlag(FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk));
            Assert.Equal(256u, maxComp);
            Assert.Equal(DokanResult.Success, ops.GetDiskFreeSpace(out var freeAvail, out var totalBytes, out var totalFree, new FakeFileInfo()));
            Assert.True(totalBytes > 0 && freeAvail > 0 && totalFree > 0);

            // Prime root cache and verify missing paths (desktop.ini, Thumbs.db, missing.txt) are rejected with 0 extra Drive API calls.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var rootEntries, rootInfo));
            Assert.Contains(rootEntries, e => e.FileName == "hello.txt" && e.Length == initialBytes.Length);
            ops.Cleanup("\\", rootInfo);
            ops.CloseFile("\\", rootInfo);

            var callsAfterRoot = ops.DirectoryListCalls;
            foreach (var missing in new[] { "\\desktop.ini", "\\Thumbs.db", "\\missing.txt" })
            {
                var probe = new FakeFileInfo();
                Assert.Equal(DokanResult.FileNotFound, ops.CreateFile(missing, DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, probe));
            }
            Assert.Equal(callsAfterRoot, ops.DirectoryListCalls);

            // Read & seek existing file via 256 KiB read-ahead buffer.
            var readInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\hello.txt", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
            var slice = new byte[10];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\hello.txt", slice, out var nRead, 6, readInfo));
            Assert.Equal(10, nRead);
            Assert.Equal("CryptDrive", Encoding.UTF8.GetString(slice));
            ops.Cleanup("\\hello.txt", readInfo);
            ops.CloseFile("\\hello.txt", readInfo);

            // In-place edit of existing <= 16 MiB file (Open + write at offset).
            var editInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\hello.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.Open, FileOptions.None, FileAttributes.Normal, editInfo));
            var patch = Encoding.UTF8.GetBytes("WORLD");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\hello.txt", patch, out var nWritten, 0, editInfo));
            Assert.Equal(5, nWritten);
            ops.Cleanup("\\hello.txt", editInfo);
            ops.CloseFile("\\hello.txt", editInfo);

            using (var checkMs = new MemoryStream())
            {
                await backend.ReadFileAsync("hello.txt", checkMs);
                Assert.Equal("WORLD CryptDrive Virtual USB!", Encoding.UTF8.GetString(checkMs.ToArray()));
            }

            // Directory create, non-empty delete blocked, rename/move, and delete.
            var dirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Directory, dirInfo));
            ops.Cleanup("\\docs", dirInfo);
            ops.CloseFile("\\docs", dirInfo);

            var moveInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\hello.txt", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveInfo));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\hello.txt", "\\docs\\renamed.txt", replace: false, moveInfo));
            ops.Cleanup("\\docs\\renamed.txt", moveInfo);
            ops.CloseFile("\\docs\\renamed.txt", moveInfo);

            // Non-empty directory delete must return DirectoryNotEmpty.
            var delDirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, delDirInfo));
            Assert.Equal(DokanResult.DirectoryNotEmpty, ops.DeleteDirectory("\\docs", delDirInfo));
            ops.Cleanup("\\docs", delDirInfo);
            ops.CloseFile("\\docs", delDirInfo);

            // Streaming write crossing 16 MiB RAM threshold into bounded Pipe (17 MiB total).
            const int totalLarge = 17 * 1024 * 1024;
            const int chunkSize = 1024 * 1024;
            var largeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\large.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, largeInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\large.bin", totalLarge, largeInfo));
            using var expectedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[chunkSize];
            for (var i = 0; i < totalLarge / chunkSize; i++)
            {
                Array.Fill(chunk, (byte)((i * 37 + 13) & 0xFF));
                expectedHash.AppendData(chunk);
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\large.bin", chunk, out var w, (long)i * chunkSize, largeInfo));
                Assert.Equal(chunkSize, w);
            }

            ops.Cleanup("\\large.bin", largeInfo);
            ops.CloseFile("\\large.bin", largeInfo);

            var expectedSha = Convert.ToHexString(expectedHash.GetHashAndReset());
            using var verifyStream = new MemoryStream();
            await backend.ReadFileAsync("large.bin", verifyStream);
            Assert.Equal(totalLarge, verifyStream.Length);
            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(verifyStream.ToArray())));

            // Delete large.bin via DeleteFile + Cleanup(DeletePending = true).
            var delFileInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\large.bin", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, delFileInfo));
            Assert.Equal(DokanResult.Success, ops.DeleteFile("\\large.bin", delFileInfo));
            delFileInfo.DeletePending = true;
            ops.Cleanup("\\large.bin", delFileInfo);
            ops.CloseFile("\\large.bin", delFileInfo);
            Assert.Null(await backend.CurrentFileAsync("large.bin"));
        }
    }

    [Fact]
    public async Task ReadFile_crossing_256KB_read_ahead_boundary_returns_full_requested_bytes()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var data = new byte[600 * 1024];
            RandomNumberGenerator.Fill(data);
            using (var ms = new MemoryStream(data))
                await backend.PutFileAsync("boundary.bin", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "BoundaryTest", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\boundary.bin", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

            // Prime the 256 KiB read-ahead window starting at offset 0.
            var head = new byte[1024];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\boundary.bin", head, out var nHead, 0, info));
            Assert.Equal(1024, nHead);
            Assert.Equal(data.AsSpan(0, 1024).ToArray(), head);

            // Read 16 KiB straddling the 256 KiB read-ahead window boundary (250 KiB .. 266 KiB).
            const int straddleOffset = 250 * 1024;
            var straddleBuf = new byte[16 * 1024];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\boundary.bin", straddleBuf, out var nStraddle, straddleOffset, info));
            Assert.Equal(straddleBuf.Length, nStraddle);
            Assert.Equal(data.AsSpan(straddleOffset, straddleBuf.Length).ToArray(), straddleBuf);

            // Large direct read (>= 256 KiB) must also return the full requested length, not a single chunk.
            var largeBuf = new byte[300 * 1024];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\boundary.bin", largeBuf, out var nLarge, 100 * 1024, info));
            Assert.Equal(largeBuf.Length, nLarge);
            Assert.Equal(data.AsSpan(100 * 1024, largeBuf.Length).ToArray(), largeBuf);

            ops.Cleanup("\\boundary.bin", info);
            ops.CloseFile("\\boundary.bin", info);
        }
    }

    private sealed class FailingStreamUploadBackend(IVaultBackend inner, int failAfterBytes) : IVaultBackend
    {
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => PutVersionAsync(vaultPath, plaintext, null, cancellationToken);
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default)
        {
            var buf = new byte[64 * 1024];
            var readTotal = 0;
            while (readTotal < failAfterBytes)
            {
                var n = await plaintext.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, failAfterBytes - readTotal)), cancellationToken);
                if (n == 0) break;
                readTotal += n;
            }
            throw new IOException("Simulated mid-stream upload failure.");
        }
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Streaming_upload_error_over_16MB_does_not_deadlock_WriteFile_or_Cleanup()
    {
        var (inner, _) = CreateTestBackend();
        var failingBackend = new FailingStreamUploadBackend(inner, failAfterBytes: 128 * 1024);
        await using (failingBackend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(failingBackend, "FailStreamTest", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\broken.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));

            // Write > 16 MiB RAM + > 32 MiB pipe backpressure buffer; must fail promptly without deadlocking.
            var writeTask = Task.Run(() =>
            {
                var chunk = new byte[1024 * 1024];
                NtStatus lastStatus = DokanResult.Success;
                for (var i = 0; i < 60; i++)
                {
                    lastStatus = ops.WriteFile("\\broken.bin", chunk, out _, (long)i * chunk.Length, info);
                    if (lastStatus != DokanResult.Success) break;
                }
                return lastStatus;
            });

            var status = await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(DokanResult.Success, status);

            await Task.Run(() =>
            {
                ops.Cleanup("\\broken.bin", info);
                ops.CloseFile("\\broken.bin", info);
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ContractB_overwriting_file_modified_remotely_after_open_does_not_clobber_remote_edit()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("v1-initial")))
                await backend.PutFileAsync("contract-b.txt", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ContractBTest", cts.Token);

            // 1. Open file for overwrite via Dokan (FileMode.Create captures v1 expectedEntry without preloading).
            var editInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.AlreadyExists, ops.CreateFile("\\contract-b.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.Read, FileMode.Create, FileOptions.None, FileAttributes.Normal, editInfo));

            // 2. Concurrent remote edit updates the file to v2 directly in the vault.
            using (var remoteMs = new MemoryStream(Encoding.UTF8.GetBytes("v2-remote-edit-must-survive")))
                await backend.PutFileAsync("contract-b.txt", remoteMs);

            // 3. Local Dokan handle writes v1-derived edit and closes; PutVersionAsync must reject the stale version.
            var localBytes = Encoding.UTF8.GetBytes("v1-stale-overwrite");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\contract-b.txt", localBytes, out _, 0, editInfo));
            ops.Cleanup("\\contract-b.txt", editInfo);
            ops.CloseFile("\\contract-b.txt", editInfo);

            using var verifyMs = new MemoryStream();
            await backend.ReadFileAsync("contract-b.txt", verifyMs);
            Assert.Equal("v2-remote-edit-must-survive", Encoding.UTF8.GetString(verifyMs.ToArray()));
        }
    }

    [Fact]
    public async Task Uncommitted_new_file_renamed_while_open_commits_under_new_name()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "RenameNewTest", cts.Token);

            // CreateNew -> Write -> MoveFile -> Cleanup (never committed under old name).
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft.tmp", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            var payload = Encoding.UTF8.GetBytes("saved-after-rename");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft.tmp", payload, out var written, 0, info));
            Assert.Equal(payload.Length, written);

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\draft.tmp", "\\final.txt", replace: false, info));
            ops.Cleanup("\\final.txt", info);
            ops.CloseFile("\\final.txt", info);

            Assert.Null(await backend.CurrentFileAsync("draft.tmp"));
            using var readMs = new MemoryStream();
            await backend.ReadFileAsync("final.txt", readMs);
            Assert.Equal("saved-after-rename", Encoding.UTF8.GetString(readMs.ToArray()));
        }
    }

    // ---------------------------------------------------------------- 3. Real end-to-end dokan2 kernel mount smoke test (runs when dokan2 is installed)

    [Fact]
    public async Task Real_dokan2_mount_read_seek_stream_17MB_rename_delete_and_unmount()
    {
        if (!DokanUsbDriveProvider.IsDriverInstalled)
        {
            output.WriteLine("dokan2 driver is not installed on this machine; skipping live kernel mount smoke test.");
            return;
        }

        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var seedBytes = new byte[600 * 1024]; // 600 KiB to test read-ahead + seek across 256 KiB windows
            RandomNumberGenerator.Fill(seedBytes);
            using (var seedMs = new MemoryStream(seedBytes))
                await backend.PutFileAsync("seed.bin", seedMs);

            var vaultId = "smoke-" + Guid.NewGuid().ToString("N")[..8];
            var changeEvents = 0;
            Action onChanged = () => Interlocked.Increment(ref changeEvents);
            DokanUsbDriveProvider.MountedDrivesChanged += onChanged;

            char mountedLetter;
            try
            {
                using var provider = new DokanUsbDriveProvider(backend, vaultId, "CryptDriveSmoke");
                provider.Start();
                Assert.NotNull(provider.MountedLetter);
                mountedLetter = provider.MountedLetter!.Value;
                Assert.Equal(mountedLetter, DokanUsbDriveProvider.MountedLetterFor(vaultId));
                Assert.True(changeEvents >= 1);

                var driveRoot = $"{mountedLetter}:\\";
                // Wait briefly for Windows to register the newly mounted drive letter.
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!Directory.Exists(driveRoot) && DateTime.UtcNow < deadline)
                    await Task.Delay(50);
                Assert.True(Directory.Exists(driveRoot), $"Mounted drive {driveRoot} did not become visible.");

                // 1. Read entire pre-existing file & verify byte-for-byte.
                var readBack = await File.ReadAllBytesAsync(Path.Combine(driveRoot, "seed.bin"));
                Assert.Equal(seedBytes, readBack);

                // 2. Seek & partial read across 256 KiB read-ahead boundary.
                using (var fs = File.OpenRead(Path.Combine(driveRoot, "seed.bin")))
                {
                    fs.Seek(300_000, SeekOrigin.Begin);
                    var slice = new byte[4096];
                    var count = await fs.ReadAsync(slice);
                    Assert.Equal(4096, count);
                    Assert.Equal(seedBytes.AsSpan(300_000, 4096).ToArray(), slice);
                }

                // 3. Small write, folder creation, rename, delete.
                var subDir = Path.Combine(driveRoot, "sub");
                Directory.CreateDirectory(subDir);
                var notePath = Path.Combine(subDir, "note.txt");
                await File.WriteAllTextAsync(notePath, "仮想USBドライブテスト", Encoding.UTF8);
                Assert.Equal("仮想USBドライブテスト", await File.ReadAllTextAsync(notePath, Encoding.UTF8));

                var renamedPath = Path.Combine(subDir, "note-renamed.txt");
                File.Move(notePath, renamedPath);
                Assert.False(File.Exists(notePath));
                Assert.True(File.Exists(renamedPath));
                File.Delete(renamedPath);
                Assert.False(File.Exists(renamedPath));
                Directory.Delete(subDir);
                Assert.False(Directory.Exists(subDir));

                // 4. Streaming large write > 16 MiB (17 MiB) with 0 local temp files created in temp dir.
                const int largeSize = 17 * 1024 * 1024;
                var largePath = Path.Combine(driveRoot, "streamed-17mb.bin");
                using var expectedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var block = new byte[512 * 1024];
                using (var ws = new FileStream(largePath, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None, 512 * 1024, FileOptions.SequentialScan))
                {
                    for (var i = 0; i < largeSize / block.Length; i++)
                    {
                        Array.Fill(block, (byte)((i * 19 + 7) & 0xFF));
                        expectedHash.AppendData(block);
                        await ws.WriteAsync(block);
                    }
                }
                var expectedSha = Convert.ToHexString(expectedHash.GetHashAndReset());
                var streamedReadBack = await File.ReadAllBytesAsync(largePath);
                Assert.Equal(largeSize, streamedReadBack.Length);
                Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(streamedReadBack)));

                File.Delete(largePath);
                Assert.False(File.Exists(largePath));
                output.WriteLine($"Live Dokan v2 smoke test passed on {driveRoot} (read, seek, 17 MiB zero-disk stream, rename, delete).");
            }
            finally
            {
                DokanUsbDriveProvider.MountedDrivesChanged -= onChanged;
            }

            // 5. Verify clean unmount on Dispose().
            Assert.Null(DokanUsbDriveProvider.MountedLetterFor(vaultId));
            var unmountDeadline = DateTime.UtcNow.AddSeconds(5);
            while (Directory.Exists($"{mountedLetter}:\\") && DateTime.UtcNow < unmountDeadline)
                await Task.Delay(50);
            Assert.False(Directory.Exists($"{mountedLetter}:\\"), $"Drive {mountedLetter}:\\ stayed mounted after Dispose.");
        }
    }

    // ---------------------------------------------------------------- 4. UI tests for VaultSettingsExperimental

    [Fact]
    public void VaultSettingsExperimental_toggle_disabled_without_driver_and_persists_with_driver()
    {
        var vaultDir = Path.Combine(_root, "ui-vault");
        Directory.CreateDirectory(vaultDir);
        var location = VaultStorage.GoogleDrivePrefix + "dokan-ui-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(location, vaultDir));
        var vault = new VaultProfile
        {
            Id = "dokan-ui-1",
            Name = "DokanUiVault",
            EncryptedFolder = location,
            DrivePath = "/My Drive/CryptDrive/DokanUiVault",
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "explorer", "DokanUiVault")
        };

        AppSettings.PathForTesting.Value = Path.Combine(_root, "ui-settings.json");
        new AppSettings { Vaults = [vault] }.Save();
        Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        StoreLicense.LicensedForTesting.Value = true;
        // Official feature: works even when ExperimentalFeatures is false (and in Store builds).
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;

        try
        {
            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);

                // Case 1: Driver NOT installed -> toggle exists in VaultSettingsExperimental, is disabled, and uses official copy without "（実験的）".
                DokanUsbDriveProvider.DriverInstalledForTesting.Value = false;
                var window1 = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var settingsWin = window1.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(settingsWin);
                    var expCard = FindByAutomationId<Border>(settingsWin!, "VaultSettingsExperimental");
                    Assert.NotNull(expCard);
                    var cardText = CollectText(expCard!);
                    Assert.Contains("仮想 USB ドライブとしてマウント", cardText);
                    Assert.DoesNotContain("（実験的）", cardText);
                    Assert.Contains("PC のローカル ストレージを一切使わず、Google ドライブを外付け USB メモリのように D ドライブや Z ドライブなどとして直接使えます。※この機能にはオープンソースの仮想ドライブ ライブラリ「Dokan」の別途インストールが必要です（標準のエクスプローラー連携はこのアプリ単体で使えます）。", cardText);
                    Assert.Contains("DokanSetup.exe", cardText);
                    Assert.Contains("Assets", cardText);
                    var toggle = FindByAutomationId<ToggleButton>(expCard!, "UsbDriveMountToggle");
                    Assert.NotNull(toggle);
                    Assert.False(toggle!.IsEnabled);
                    Assert.Equal("Dokan Library（v2）を別途インストールすると有効化できます", toggle.ToolTip as string);
                    Assert.Null(FindByAutomationId<ComboBox>(expCard!, "UsbDriveLetterCombo"));
                    var openDokanBtn = FindByAutomationId<Button>(expCard!, "OpenDokanDownloadButton");
                    Assert.NotNull(openDokanBtn);
                    Assert.True(openDokanBtn!.IsEnabled);
                    Assert.Equal(DokanUsbDriveProvider.OfficialReleasesUrl, openDokanBtn.ToolTip as string);
                    Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Top, ToolTipService.GetPlacement(openDokanBtn));
                    var btnPanel = Assert.IsType<StackPanel>(openDokanBtn.Content);
                    Assert.Equal(Orientation.Horizontal, btnPanel.Orientation);
                    Assert.Contains(btnPanel.Children.OfType<System.Windows.Shapes.Path>(), _ => true);
                    Assert.Contains(btnPanel.Children.OfType<TextBlock>(), tb => tb.Text == "Dokan 公式ページを開く");
                    Assert.Contains(btnPanel.Children.OfType<TextBlock>(), tb => tb.Text == "\uE8A7");
                    string? openedUrl = null;
                    var prevBrowser = CryptDriveWindow.OpenBrowserForTesting.Value;
                    CryptDriveWindow.OpenBrowserForTesting.Value = url => openedUrl = url;
                    try
                    {
                        openDokanBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.Equal(DokanUsbDriveProvider.OfficialReleasesUrl, openedUrl);
                    }
                    finally
                    {
                        CryptDriveWindow.OpenBrowserForTesting.Value = prevBrowser;
                    }
                    window1.CloseVaultSettingsForTesting();
                }
                finally
                {
                    window1.AllowClose = true;
                    window1.Close();
                }

                // Case 2: Driver installed -> sub-options always visible (greyed out when OFF, enabled when ON), pending edits discarded on cancel, and persisted only when clicking OK（設定を適用）.
                DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
                var window2 = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    const string subOptionDisabledReason = "「仮想 USB ドライブとしてマウント」をオンにすると設定できます";

                    // 2a. Discard pending changes when closed without clicking apply button.
                    var cancelWin = window2.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(cancelWin);
                    var cancelCard = FindByAutomationId<Border>(cancelWin!, "VaultSettingsExperimental");
                    Assert.NotNull(cancelCard);
                    var cancelCardText = CollectText(cancelCard!);
                    Assert.Contains("仮想ドライブ ライブラリ（Dokan）を使い、PC のローカル ストレージを一切消費せず Google ドライブを外付け USB メモリのように D ドライブや Z ドライブなどとして直接使えます（通常の同期フォルダーから切り替わります）。", cancelCardText);
                    Assert.DoesNotContain("（実験的）", cancelCardText);
                    var cancelToggle = FindByAutomationId<ToggleButton>(cancelCard!, "UsbDriveMountToggle");
                    var cancelSubOptions = FindByAutomationId<StackPanel>(cancelCard!, "UsbDriveSubOptions");
                    var cancelCombo = FindByAutomationId<ComboBox>(cancelCard!, "UsbDriveLetterCombo");
                    var cancelSharedToggle = FindByAutomationId<ToggleButton>(cancelCard!, "UsbAllowOtherSessionsToggle");
                    Assert.NotNull(cancelToggle);
                    Assert.NotNull(cancelSubOptions);
                    Assert.NotNull(cancelCombo);
                    Assert.NotNull(cancelSharedToggle);
                    Assert.Null(FindByAutomationId<Button>(cancelCard!, "OpenDokanDownloadButton"));
                    Assert.True(cancelToggle!.IsEnabled);
                    Assert.Equal(Visibility.Visible, cancelSubOptions!.Visibility);
                    Assert.Equal(1.0, cancelSubOptions.Opacity);
                    Assert.False(cancelCombo!.IsEnabled);
                    Assert.Equal(1.0, cancelCombo.Opacity);
                    Assert.Equal(subOptionDisabledReason, cancelCombo.ToolTip as string);
                    Assert.False(cancelSharedToggle!.IsEnabled);
                    Assert.Equal(subOptionDisabledReason, cancelSharedToggle.ToolTip as string);
                    var cancelLabelPanels = cancelSubOptions.Children.OfType<Grid>().Select(row => row.Children[0]).ToList();
                    Assert.Equal(2, cancelLabelPanels.Count);
                    Assert.All(cancelLabelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));

                    cancelToggle.IsChecked = true;
                    cancelToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, cancelSubOptions.Visibility);
                    Assert.Equal(1.0, cancelSubOptions.Opacity);
                    Assert.True(cancelCombo.IsEnabled);
                    Assert.Null(cancelCombo.ToolTip);
                    Assert.True(cancelSharedToggle.IsEnabled);
                    Assert.Null(cancelSharedToggle.ToolTip);
                    Assert.All(cancelLabelPanels, label => Assert.Equal(1.0, label.Opacity));
                    cancelCombo.SelectedItem = cancelCombo.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == "K");
                    // Not yet saved before pressing OK（設定を適用）.
                    Assert.False(Assert.Single(AppSettings.Load().Vaults).UsbDriveMount);
                    Assert.Equal("", Assert.Single(AppSettings.Load().Vaults).UsbDriveLetter);
                    window2.CloseVaultSettingsForTesting();
                    Assert.False(Assert.Single(AppSettings.Load().Vaults).UsbDriveMount);

                    // 2b. Apply pending changes by clicking VaultSettingsApplyButton ("OK（設定を適用）").
                    var settingsWin = window2.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(settingsWin);
                    var expCard = FindByAutomationId<Border>(settingsWin!, "VaultSettingsExperimental");
                    Assert.NotNull(expCard);
                    var toggle = FindByAutomationId<ToggleButton>(expCard!, "UsbDriveMountToggle");
                    var subOptions = FindByAutomationId<StackPanel>(expCard!, "UsbDriveSubOptions");
                    var combo = FindByAutomationId<ComboBox>(expCard!, "UsbDriveLetterCombo");
                    var applyBtn = FindByAutomationId<Button>(settingsWin!, "VaultSettingsApplyButton");
                    Assert.NotNull(toggle);
                    Assert.NotNull(subOptions);
                    Assert.NotNull(combo);
                    Assert.NotNull(applyBtn);
                    Assert.Equal("OK（設定を適用）", applyBtn!.Content as string);
                    Assert.Equal(Visibility.Visible, subOptions!.Visibility);
                    Assert.Equal(1.0, subOptions.Opacity);
                    Assert.False(combo!.IsEnabled);

                    toggle!.IsChecked = true;
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.True(combo.IsEnabled);
                    combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == "M");
                    // Still pending until OK（設定を適用） is clicked.
                    Assert.False(Assert.Single(AppSettings.Load().Vaults).UsbDriveMount);

                    applyBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    WaitForDispatcherCondition(() => window2.OpenVaultSettingsIdForTesting is null, TimeSpan.FromSeconds(5));

                    var afterApply = Assert.Single(AppSettings.Load().Vaults);
                    Assert.True(afterApply.UsbDriveMount);
                    Assert.Equal("M", afterApply.UsbDriveLetter);

                    // 2c. Re-opening settings shows virtual USB metadata and enabled sub-options.
                    var usbWin = window2.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(usbWin);
                    var syncFolderText = FindByAutomationId<TextBlock>(usbWin!, "VaultInfoSyncFolder");
                    Assert.NotNull(syncFolderText);
                    Assert.Equal("仮想 USB ドライブ（接続時にマウント）", syncFolderText!.Text);
                    Assert.Contains("PC のローカル ストレージを一切使わず、メモリ経由で外付け USB メモリのように直接読み書きします。",
                        System.Windows.Automation.AutomationProperties.GetHelpText(syncFolderText));
                    var usbSubOptions = FindByAutomationId<StackPanel>(usbWin!, "UsbDriveSubOptions");
                    var usbCombo = FindByAutomationId<ComboBox>(usbWin!, "UsbDriveLetterCombo");
                    Assert.NotNull(usbSubOptions);
                    Assert.NotNull(usbCombo);
                    Assert.Equal(Visibility.Visible, usbSubOptions!.Visibility);
                    Assert.True(usbCombo!.IsEnabled);
                    window2.CloseVaultSettingsForTesting();

                    // 2d. When driver becomes missing while vault.UsbDriveMount == true:
                    //     - VaultInfoSyncFolder falls back honestly to SyncFolder (not virtual USB text).
                    //     - UsbDriveMountToggle stays enabled so the user can turn it OFF (then disables & refuses turning back ON).
                    DokanUsbDriveProvider.DriverInstalledForTesting.Value = false;
                    var missingWin = window2.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(missingWin);
                    var fallbackSyncText = FindByAutomationId<TextBlock>(missingWin!, "VaultInfoSyncFolder");
                    Assert.NotNull(fallbackSyncText);
                    Assert.NotEqual("仮想 USB ドライブ（解錠時にマウント）", fallbackSyncText!.Text);
                    Assert.Contains("DokanUiVault", fallbackSyncText.Text);
                    Assert.Contains("開いたファイルと「常に保持する」にしたファイルだけがこのPCに保存されます。",
                        System.Windows.Automation.AutomationProperties.GetHelpText(fallbackSyncText));
                    var missingExpCard = FindByAutomationId<Border>(missingWin!, "VaultSettingsExperimental");
                    Assert.NotNull(missingExpCard);
                    var missingToggle = FindByAutomationId<ToggleButton>(missingExpCard!, "UsbDriveMountToggle");
                    Assert.NotNull(missingToggle);
                    Assert.True(missingToggle!.IsChecked);
                    Assert.True(missingToggle.IsEnabled);

                    // Turn OFF while Dokan is missing -> stays unchecked and becomes disabled with tooltip.
                    missingToggle.IsChecked = false;
                    missingToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(missingToggle.IsChecked);
                    Assert.False(missingToggle.IsEnabled);
                    Assert.Equal("Dokan Library（v2）を別途インストールすると有効化できます", missingToggle.ToolTip as string);

                    // Refuses turning back ON while Dokan is missing.
                    missingToggle.IsChecked = true;
                    missingToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(missingToggle.IsChecked);

                    // Applying persists UsbDriveMount = false.
                    var missingApplyBtn = FindByAutomationId<Button>(missingWin!, "VaultSettingsApplyButton");
                    Assert.NotNull(missingApplyBtn);
                    missingApplyBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    WaitForDispatcherCondition(() => window2.OpenVaultSettingsIdForTesting is null, TimeSpan.FromSeconds(5));
                    Assert.False(Assert.Single(AppSettings.Load().Vaults).UsbDriveMount);
                }
                finally
                {
                    window2.AllowClose = true;
                    window2.Close();
                }
            });
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            Google.GoogleAccount.SignedInForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public void Exclusive_mount_mode_helpers_and_drive_icon_registry_and_dev_icon_filenames()
    {
        // 1. Exclusive mount mode: UsesVirtualUsb and UsesExplorerSync are mutually exclusive without requiring ExperimentalFeatures.
        var vault = new VaultProfile
        {
            Id = "excl-1", Name = "Exclusive", EncryptedFolder = "googledrive:excl",
            ExplorerSync = true, SyncFolder = @"C:\Vaults\Exclusive", UsbDriveMount = true
        };
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        try
        {
            Assert.True(TrayApplication.UsesVirtualUsb(vault));
            Assert.False(TrayApplication.UsesExplorerSync(vault));

            var normalVault = vault with { UsbDriveMount = false };
            Assert.False(TrayApplication.UsesVirtualUsb(normalVault));
            Assert.True(TrayApplication.UsesExplorerSync(normalVault));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
        }

        // 2. Production uses official CryptDrive.ico / CryptDrive-explorer.ico; dev mode switches to isolated yellow -dev icon filenames.
        VaultCatalog.IsDevModeForTesting.Value = false;
        try
        {
            Assert.Equal("PlainDrive.ico", Path.GetFileName(AppIcon.IconFile));
            Assert.Equal("PlainDrive-explorer.ico", Path.GetFileName(AppIcon.ExplorerIconFile));
            VaultCatalog.IsDevModeForTesting.Value = true;
            Assert.Equal("PlainDrive-dev.ico", Path.GetFileName(AppIcon.IconFile));
            Assert.Equal("PlainDrive-explorer-dev.ico", Path.GetFileName(AppIcon.ExplorerIconFile));
        }
        finally
        {
            VaultCatalog.IsDevModeForTesting.Value = null;
        }

        // 3. Drive icon registry writes CryptDriveManaged=1 + DefaultIcon, never deletes user-owned keys, and cleans stale keys.
        var testRegBase = $@"Software\CryptDriveTests\Drives-{Guid.NewGuid():N}";
        DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = testRegBase;
        try
        {
            DokanUsbDriveProvider.RegisterDriveIcon('Z');
            using (var zKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Z"))
            {
                Assert.NotNull(zKey);
                Assert.Equal(1, zKey!.GetValue(AppBrand.DriveIconMarker));
                using var defIcon = zKey.OpenSubKey("DefaultIcon");
                Assert.Equal($"\"{AppIcon.IconFile}\",0", defIcon?.GetValue(""));
            }

            // User-customized key on Y (no CryptDriveManaged=1) must NEVER be touched by UnregisterDriveIcon or CleanupStaleDriveIcons.
            using (var yKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\Y"))
            using (var yIcon = yKey.CreateSubKey("DefaultIcon"))
                yIcon.SetValue("", @"C:\custom\my.ico,0");

            DokanUsbDriveProvider.UnregisterDriveIcon('Y');
            using (var yCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Y"))
                Assert.NotNull(yCheck);

            // Stale cleanup removes Z when Z is not mounted in logicalDrivesMask, keeps X when X is mounted, keeps user key Y.
            DokanUsbDriveProvider.RegisterDriveIcon('X');
            DokanUsbDriveProvider.CleanupStaleDriveIcons(MaskFor('C', 'X'));

            using (var zAfter = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Z"))
                Assert.Null(zAfter);
            using (var xAfter = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\X"))
                Assert.NotNull(xAfter);
            using (var yAfter = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Y"))
                Assert.NotNull(yAfter);

            DokanUsbDriveProvider.UnregisterDriveIcon('X');
            using (var xRemoved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\X"))
                Assert.Null(xRemoved);
        }
        finally
        {
            DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = null;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRegBase, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task HasActiveWrites_tracks_open_dirty_write_sessions()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ActiveWritesTest", cts.Token);
            Assert.False(ops.HasActiveWrites);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\writing.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.True(ops.HasActiveWrites);

            var bytes = Encoding.UTF8.GetBytes("in-flight");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\writing.txt", bytes, out _, 0, info));
            Assert.True(ops.HasActiveWrites);

            ops.Cleanup("\\writing.txt", info);
            ops.CloseFile("\\writing.txt", info);
            Assert.False(ops.HasActiveWrites);
        }
    }

    [Fact]
    public async Task Concurrent_overlapping_ReadFile_on_single_handle_returns_exact_plaintext()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            const int chunkCount = 16;
            const int chunkSize = 512 * 1024;
            var plaintext = new byte[chunkCount * chunkSize];
            RandomNumberGenerator.Fill(plaintext);
            using (var ms = new MemoryStream(plaintext))
                await backend.PutFileAsync("parallel-read.bin", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ParallelReadTest", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\parallel-read.bin", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

            using var startGate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, chunkCount).Select(index => Task.Run(() =>
            {
                startGate.Wait(cts.Token);
                var buf = new byte[chunkSize];
                var offset = (long)index * chunkSize;
                var status = ops.ReadFile("\\parallel-read.bin", buf, out var read, offset, info);
                return (Index: index, Status: status, Read: read, Data: buf);
            })).ToArray();

            startGate.Set();
            var results = await Task.WhenAll(tasks);

            foreach (var r in results)
            {
                Assert.Equal(DokanResult.Success, r.Status);
                Assert.Equal(chunkSize, r.Read);
                Assert.Equal(plaintext.AsSpan(r.Index * chunkSize, chunkSize).ToArray(), r.Data);
            }

            ops.Cleanup("\\parallel-read.bin", info);
            ops.CloseFile("\\parallel-read.bin", info);
        }
    }

    [Fact]
    public async Task Out_of_order_overlapping_WriteFile_in_streaming_mode_reorders_and_aborts_unfilled_gap()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ReorderWriteTest", cts.Token);

            const int chunkSize = 4 * 1024 * 1024;
            const int totalSize = 20 * 1024 * 1024; // > 16 MiB RamBufferThreshold -> enters Pipe streaming immediately
            var expected = new byte[totalSize];
            RandomNumberGenerator.Fill(expected);
            var expectedSha = Convert.ToHexString(SHA256.HashData(expected));

            // 1. Pre-sized 20 MiB file (> 16 MiB threshold) starts Pipe streaming immediately even with out-of-order writes
            //    (0, 8 MiB, 4 MiB, 12 MiB, 16 MiB), and commits exact SHA-256.
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\reordered.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\reordered.bin", totalSize, info));

            foreach (var chunkIndex in new[] { 0, 2, 1, 3, 4 })
            {
                var slice = expected.AsSpan(chunkIndex * chunkSize, chunkSize).ToArray();
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\reordered.bin", slice, out var written, (long)chunkIndex * chunkSize, info));
                Assert.Equal(chunkSize, written);
            }
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\reordered.bin", info));
            ops.Cleanup("\\reordered.bin", info);
            ops.CloseFile("\\reordered.bin", info);

            using (var verifyMs = new MemoryStream())
            {
                await backend.ReadFileAsync("reordered.bin", verifyMs);
                Assert.Equal(totalSize, verifyMs.Length);
                Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(verifyMs.ToArray())));
            }

            // 2. Unfilled gap at Cleanup aborts without committing corrupt/truncated data.
            var gapInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\gapped.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, gapInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\gapped.bin", totalSize, gapInfo));

            // Write offsets 0 and 8 MiB, leaving 4 MiB..8 MiB unfilled.
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\gapped.bin", expected[..chunkSize], out _, 0, gapInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\gapped.bin", expected[(2 * chunkSize)..(3 * chunkSize)], out _, 2L * chunkSize, gapInfo));

            ops.Cleanup("\\gapped.bin", gapInfo);
            ops.CloseFile("\\gapped.bin", gapInfo);

            Assert.Null(await backend.CurrentFileAsync("gapped.bin"));
        }
    }

    [Fact]
    public void WindowIdentity_EffectiveId_and_relaunch_isolate_dev_experimental_taskbar_icon()
    {
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
        VaultCatalog.IsDevModeForTesting.Value = false;
        try
        {
            Assert.Equal(WindowIdentity.Settings, WindowIdentity.EffectiveId(WindowIdentity.Settings));
            Assert.Equal(WindowIdentity.Explorer, WindowIdentity.EffectiveId(WindowIdentity.Explorer));

            // Dev mode without ExperimentalFeatures: Dev AUMID + (Dev) display name, no --dev-experimental flag.
            VaultCatalog.IsDevModeForTesting.Value = true;
            Assert.Equal("hinatamaxxx.PlainDrive.Dev.Settings", WindowIdentity.EffectiveId(WindowIdentity.Settings));
            Assert.Equal("hinatamaxxx.PlainDrive.Dev.Explorer", WindowIdentity.EffectiveId(WindowIdentity.Explorer));

            OnSta(() =>
            {
                var exe = Environment.ProcessPath!;
                var win = new Window { Width = 1, Height = 1, ShowInTaskbar = false };
                try
                {
                    var handle = new System.Windows.Interop.WindowInteropHelper(win).EnsureHandle();
                    Assert.True(WindowIdentity.Set(handle, WindowIdentity.Settings));
                    Assert.Equal("hinatamaxxx.PlainDrive.Dev.Settings", WindowIdentity.GetProperty(handle, 5));
                    Assert.Equal($"\"{exe}\" settings", WindowIdentity.GetProperty(handle, 2));
                    Assert.Equal($"{AppIcon.IconFile},0", WindowIdentity.GetProperty(handle, 3));
                    Assert.Equal("PlainDrive (Dev)", WindowIdentity.GetProperty(handle, 4));

                    // With ExperimentalFeatures active: also appends --dev-experimental to RelaunchCommand.
                    VaultCatalog.ExperimentalFeaturesForTesting.Value = true;
                    Assert.True(WindowIdentity.Set(handle, WindowIdentity.Settings));
                    Assert.Equal($"\"{exe}\" settings --dev-experimental", WindowIdentity.GetProperty(handle, 2));
                }
                finally { win.Close(); }
            });
        }
        finally
        {
            VaultCatalog.IsDevModeForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
        }
    }

    private sealed class CountingReadBackend(IVaultBackend inner) : IVaultBackend
    {
        private int _openReadCalls;
        private int _handleReadCalls;
        private int _listChildrenCalls;

        public int OpenReadCalls => Volatile.Read(ref _openReadCalls);
        public int HandleReadCalls => Volatile.Read(ref _handleReadCalls);
        public int ListChildrenCalls => Volatile.Read(ref _listChildrenCalls);

        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _listChildrenCalls);
            return inner.ListChildrenAsync(directory, cancellationToken);
        }
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) =>
            OpenReadAsync(vaultPath, expectedSize, expectedVersion: null, cancellationToken);
        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openReadCalls);
            var handle = await inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
            return new VaultReadHandle((offset, destination, ct) =>
            {
                Interlocked.Increment(ref _handleReadCalls);
                return handle.ReadAsync(offset, destination, ct);
            }, handle);
        }
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class CountingStorageForReadAhead(IVaultStorage inner) : IVaultStorage
    {
        private int _rangeReads;
        private long _rangeBytes;
        public int RangeReads => Volatile.Read(ref _rangeReads);
        public long RangeBytes => Volatile.Read(ref _rangeBytes);
        public void Reset() { Interlocked.Exchange(ref _rangeReads, 0); Interlocked.Exchange(ref _rangeBytes, 0); }

        public string Location => inner.Location;
        public bool IsRemote => inner.IsRemote;
        public StorageEntry? Find(string path) => inner.Find(path);
        public IReadOnlyList<StorageEntry> List(string directory) => inner.List(directory);
        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);
        public Task WriteAsync(string path, long length, DateTime? modifiedUtc, Func<Stream, Task> write, CancellationToken cancellationToken) =>
            inner.WriteAsync(path, length, modifiedUtc, write, cancellationToken);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public void Delete(string path) => inner.Delete(path);
        public void Move(string oldPath, string newPath) => inner.Move(oldPath, newPath);
        public void Dispose() => inner.Dispose();

        public async Task<IStorageReadSession> OpenReadSessionAsync(string path, string? expectedVersion, CancellationToken cancellationToken)
        {
            var session = await inner.OpenReadSessionAsync(path, expectedVersion, cancellationToken);
            return new CountingSession(this, session);
        }

        private sealed class CountingSession(CountingStorageForReadAhead owner, IStorageReadSession inner) : IStorageReadSession
        {
            public string ObjectId => inner.ObjectId;
            public string Revision => inner.Revision;
            public bool Shareable => inner.Shareable;
            public long Length => inner.Length;
            public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken, Action<int>? received = null)
            {
                Interlocked.Increment(ref owner._rangeReads);
                var n = await inner.ReadAtAsync(offset, destination, cancellationToken, received);
                Interlocked.Add(ref owner._rangeBytes, n);
                return n;
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    [Fact]
    public async Task Shared_8MiB_block_cache_coalesces_16_concurrent_1MiB_reads_and_handles_random_seek()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new CountingReadBackend(inner);
        await using (backend)
        {
            const int totalSize = 22 * 1024 * 1024;
            const int sliceSize = 1024 * 1024;
            const int concurrentSlices = 16; // 0..16 MiB
            var plaintext = new byte[totalSize];
            RandomNumberGenerator.Fill(plaintext);
            using (var ms = new MemoryStream(plaintext))
                await backend.PutFileAsync("video.mp4", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "BlockCacheTest", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\video.mp4", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

            // Use 16 dedicated OS threads with readiness + slice-0 head-start barriers so 2-vCPU CI runners
            // exercise genuine 16-way concurrent reads rather than .NET ThreadPool LIFO reverse serialization.
            using var ready = new CountdownEvent(concurrentSlices);
            using var slice0Gate = new ManualResetEventSlim(false);
            using var startGate = new ManualResetEventSlim(false);
            var results = new (int Index, NtStatus Status, int Read, byte[] Data)[concurrentSlices];
            var errors = new Exception?[concurrentSlices];
            var threads = new Thread[concurrentSlices];
            for (var i = 0; i < concurrentSlices; i++)
            {
                var index = i;
                var thread = new Thread(() =>
                {
                    try
                    {
                        ready.Signal();
                        if (index == 0)
                        {
                            slice0Gate.Wait(cts.Token);
                            startGate.Set();
                        }
                        else
                        {
                            startGate.Wait(cts.Token);
                        }
                        var buf = new byte[sliceSize];
                        var offset = (long)index * sliceSize;
                        var status = ops.ReadFile("\\video.mp4", buf, out var read, offset, info);
                        results[index] = (Index: index, Status: status, Read: read, Data: buf);
                    }
                    catch (Exception ex)
                    {
                        errors[index] = ex;
                    }
                })
                {
                    IsBackground = true,
                    Name = $"DokanReadCoalesce-{index}"
                };
                threads[index] = thread;
                thread.Start();
            }

            try
            {
                ready.Wait(cts.Token);
                slice0Gate.Set();
                foreach (var thread in threads) thread.Join();
            }
            finally
            {
                startGate.Set();
            }

            foreach (var err in errors)
                if (err is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();

            foreach (var r in results)
            {
                Assert.Equal(DokanResult.Success, r.Status);
                Assert.Equal(sliceSize, r.Read);
                Assert.Equal(plaintext.AsSpan(r.Index * sliceSize, sliceSize).ToArray(), r.Data);
            }

            Assert.Equal(1, backend.OpenReadCalls);

            // Random seek to near EOF (MP4 moov atom at 20 MiB) and back to 0 must return exact bytes.
            const int moovOffset = 20 * 1024 * 1024;
            var moovBuf = new byte[64 * 1024];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\video.mp4", moovBuf, out var moovRead, moovOffset, info));
            Assert.Equal(moovBuf.Length, moovRead);
            Assert.Equal(plaintext.AsSpan(moovOffset, moovBuf.Length).ToArray(), moovBuf);

            var headBuf = new byte[64 * 1024];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\video.mp4", headBuf, out var headRead, 0, info));
            Assert.Equal(headBuf.Length, headRead);
            Assert.Equal(plaintext.AsSpan(0, headBuf.Length).ToArray(), headBuf);

            ops.Cleanup("\\video.mp4", info);
            ops.CloseFile("\\video.mp4", info);
        }
    }

    [Fact]
    public async Task Incremental_dirCache_updates_avoid_relisting_parent_across_20_sequential_file_writes()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new CountingReadBackend(inner);
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "DirCacheTest", cts.Token);

            const int fileCount = 20;
            for (var i = 0; i < fileCount; i++)
            {
                var fileName = $"\\item-{i:D2}.txt";
                var payload = Encoding.UTF8.GetBytes($"payload-{i:D2}-content");
                var writeInfo = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile(fileName, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, writeInfo));
                Assert.Equal(DokanResult.Success, ops.WriteFile(fileName, payload, out var written, 0, writeInfo));
                Assert.Equal(payload.Length, written);
                ops.Cleanup(fileName, writeInfo);
                ops.CloseFile(fileName, writeInfo);
            }

            // FindFiles on root must list all 20 newly written files accurately with at most 1 ListChildrenAsync call total.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var entries, rootInfo));
            ops.Cleanup("\\", rootInfo);
            ops.CloseFile("\\", rootInfo);

            Assert.True(ops.DirectoryListCalls <= 1, $"Expected <= 1 directory list call for 20 writes, got {ops.DirectoryListCalls}.");
            Assert.True(backend.ListChildrenCalls <= 1, $"Expected <= 1 backend ListChildrenAsync call for 20 writes, got {backend.ListChildrenCalls}.");
            Assert.Equal(fileCount, entries.Count);
            for (var i = 0; i < fileCount; i++)
            {
                var expectedName = $"item-{i:D2}.txt";
                var expectedLen = Encoding.UTF8.GetByteCount($"payload-{i:D2}-content");
                Assert.Contains(entries, e => e.FileName == expectedName && e.Length == expectedLen);
            }
        }
    }

    private sealed class DoubleBufferTestDriveHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        private int _concurrentPuts;
        public int MaxConcurrentPuts;
        public List<(long From, long To, long? Total)> PutRanges { get; } = [];
        public MemoryStream Received { get; } = new();
        public long ExpectedTotal;
        public int? FailOnPutIndex;
        public TaskCompletionSource<bool>? FirstPutEntered;
        public TaskCompletionSource<bool>? AllowFirstPutToFinish;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("uploadType=resumable"))
            {
                ExpectedTotal = request.Headers.TryGetValues("X-Upload-Content-Length", out var vals) ? long.Parse(vals.Single()) : -1;
                var start = new HttpResponseMessage(HttpStatusCode.OK);
                start.Headers.Location = new Uri("https://double-buffer.example/session");
                return start;
            }
            if (request.Method == HttpMethod.Delete && url.StartsWith("https://double-buffer.example/session", StringComparison.Ordinal))
            {
                return new HttpResponseMessage((HttpStatusCode)499);
            }
            if (url.StartsWith("https://double-buffer.example/session", StringComparison.Ordinal))
            {
                var active = Interlocked.Increment(ref _concurrentPuts);
                lock (_gate)
                {
                    if (active > MaxConcurrentPuts) MaxConcurrentPuts = active;
                }
                try
                {
                    var range = request.Content!.Headers.ContentRange!;
                    var body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                    int putIndex;
                    lock (_gate)
                    {
                        putIndex = PutRanges.Count;
                        if (range.From != Received.Length)
                            throw new InvalidOperationException($"Out-of-order PUT: expected offset {Received.Length}, got {range.From}");
                        PutRanges.Add((range.From!.Value, range.To!.Value, range.Length));
                    }

                    if (putIndex == 0 && FirstPutEntered is not null && AllowFirstPutToFinish is not null)
                    {
                        FirstPutEntered.TrySetResult(true);
                        await AllowFirstPutToFinish.Task.WaitAsync(cancellationToken);
                    }

                    if (FailOnPutIndex == putIndex)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden)
                        {
                            Content = new StringContent("""{"error":{"message":"Simulated permanent chunk error","errors":[{"reason":"forbidden"}]}}""", Encoding.UTF8, "application/json")
                        };
                    }

                    long totalReceived;
                    lock (_gate)
                    {
                        Received.Write(body, 0, body.Length);
                        totalReceived = Received.Length;
                    }

                    var finalTotal = range.Length ?? ExpectedTotal;
                    if (finalTotal >= 0 && totalReceived == finalTotal)
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent($$"""{"id":"dbl1","name":"stream.c9r","mimeType":"application/octet-stream","size":"{{totalReceived}}","modifiedTime":"2026-10-27T00:00:00.000Z","parents":["folder"]}""", Encoding.UTF8, "application/json")
                        };
                    }

                    var partial = new HttpResponseMessage((HttpStatusCode)308);
                    partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{totalReceived - 1}");
                    return partial;
                }
                finally
                {
                    Interlocked.Decrement(ref _concurrentPuts);
                }
            }
            throw new InvalidOperationException("Unexpected request: " + url);
        }
    }

    [Fact]
    public async Task DoubleBuffered_ChunkedUploadStream_overlaps_fill_with_PUT_preserves_order_and_propagates_background_error()
    {
        // Use 2 MiB chunk size so 3.5x = 7 MiB exceeds DriveApi.SmallUpload (5 MiB) and exercises resumable ChunkedUploadStream.
        const int chunkSize = 2 * 1024 * 1024;
        const int payloadSize = (chunkSize * 3) + (chunkSize / 2); // 3.5 * ChunkSize (7 MiB)
        var payload = new byte[payloadSize];
        RandomNumberGenerator.Fill(payload);
        var expectedSha = Convert.ToHexString(SHA256.HashData(payload));
        var expectedMd5 = Convert.ToHexString(MD5.HashData(payload));

        // 1. Happy path: 3.5x chunk upload overlaps chunk 1 fill with chunk 0 PUT, keeps strict sequential PUT order, matches SHA-256 & MD5.
        var handler = new DoubleBufferTestDriveHandler
        {
            FirstPutEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            AllowFirstPutToFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var api = new DriveApi(_ => Task.FromResult("token"), handler)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1),
            ChunkSize = chunkSize
        };

        var chunk1FilledWhilePut0InFlight = false;
        var item = await api.UploadAsync("folder", "stream.c9r", payload.Length, null, async stream =>
        {
            // Write chunk 0 -> launches PUT 0 in background without blocking.
            await stream.WriteAsync(payload.AsMemory(0, chunkSize));
            await handler.FirstPutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Fill almost all of chunk 1 while PUT 0 is still blocked in flight (proves double-buffering overlap!).
            await stream.WriteAsync(payload.AsMemory(chunkSize, chunkSize - 1024));
            chunk1FilledWhilePut0InFlight = !handler.AllowFirstPutToFinish.Task.IsCompleted;

            // Release PUT 0 and finish writing the remaining bytes through 3.5x chunks.
            handler.AllowFirstPutToFinish.TrySetResult(true);
            var pos = (2 * chunkSize) - 1024;
            while (pos < payload.Length)
            {
                var step = Math.Min(65_537, payload.Length - pos);
                await stream.WriteAsync(payload.AsMemory(pos, step));
                pos += step;
            }
        }, CancellationToken.None);

        Assert.True(chunk1FilledWhilePut0InFlight, "Expected chunk 1 to be filled in RAM while chunk 0 PUT was still in flight.");
        Assert.Equal(1, handler.MaxConcurrentPuts);
        Assert.Equal(4, handler.PutRanges.Count);
        Assert.Equal((0L, chunkSize - 1L, (long?)payloadSize), handler.PutRanges[0]);
        Assert.Equal((chunkSize, (2L * chunkSize) - 1, (long?)payloadSize), handler.PutRanges[1]);
        Assert.Equal((2L * chunkSize, (3L * chunkSize) - 1, (long?)payloadSize), handler.PutRanges[2]);
        Assert.Equal((3L * chunkSize, payloadSize - 1L, (long?)payloadSize), handler.PutRanges[3]);
        Assert.Equal(payloadSize, item.Size);

        var uploaded = handler.Received.ToArray();
        Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(uploaded)));
        Assert.Equal(expectedMd5, Convert.ToHexString(MD5.HashData(uploaded)));

        // 2. Background _inFlightTask failure propagates cleanly without deadlock or unobserved task exception.
        var failingHandler = new DoubleBufferTestDriveHandler { FailOnPutIndex = 0 };
        var failingApi = new DriveApi(_ => Task.FromResult("token"), failingHandler)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1),
            ChunkSize = chunkSize
        };

        var err = await Assert.ThrowsAsync<DriveApiException>(() =>
            failingApi.UploadAsync("folder", "fail.c9r", payload.Length, null, async stream =>
            {
                for (var pos = 0; pos < payload.Length; pos += 128 * 1024)
                    await stream.WriteAsync(payload.AsMemory(pos, Math.Min(128 * 1024, payload.Length - pos)));
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(HttpStatusCode.Forbidden, err.StatusCode);

        // 3. Writer throws while chunk 0 PUT is still in flight -> DisposeAsync cancels & drains in-flight PUT cleanly without hanging.
        var abortHandler = new DoubleBufferTestDriveHandler
        {
            FirstPutEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            AllowFirstPutToFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var abortApi = new DriveApi(_ => Task.FromResult("token"), abortHandler)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1),
            ChunkSize = chunkSize
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            abortApi.UploadAsync("folder", "abort.c9r", payload.Length, null, async stream =>
            {
                await stream.WriteAsync(payload.AsMemory(0, chunkSize));
                await abortHandler.FirstPutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException("Simulated writer crash while PUT 0 is in flight.");
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---------------------------------------------------------------- 5. Red-Team hardening & ★1 Cloud Status regression tests

    private sealed class DelayedFirstListBackend(IVaultBackend inner) : IVaultBackend
    {
        private int _listCount;
        public TaskCompletionSource<bool> FirstListEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowFirstListToFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public VaultIndex Index => inner.Index;
        public async Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.ListChildrenAsync(directory, cancellationToken);
            if (directory == "" && Interlocked.Increment(ref _listCount) == 1)
            {
                FirstListEntered.TrySetResult(true);
                await AllowFirstListToFinish.Task.WaitAsync(cancellationToken);
            }
            return snapshot;
        }
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task GenerationStamped_dirCache_ignores_stale_concurrent_ListChildrenAsync_snapshot_after_commit()
    {
        var (inner, _) = CreateTestBackend();
        var delayed = new DelayedFirstListBackend(inner);
        await using (delayed)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(delayed, "DirGenAbaTest", cts.Token);

            // 1. Start a root listing that captures an empty snapshot and pauses before caching it.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            var staleFindTask = Task.Run(() => ops.FindFiles("\\", out var staleEntries, rootInfo));
            await delayed.FirstListEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. While the stale snapshot is in flight, commit a new file directly into the vault & invalidate/upsert via Dokan.
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("fresh-commit")))
                await inner.PutFileAsync("fresh.txt", ms);
            ops.InvalidateDirectory("");

            // 3. Release the stale listing; generation mismatch must prevent it from poisoning _dirCache.
            delayed.AllowFirstListToFinish.TrySetResult(true);
            Assert.Equal(DokanResult.Success, await staleFindTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // 4. Subsequent FindFiles must NOT see the stale empty snapshot — it must relist and see fresh.txt.
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var afterEntries, rootInfo));
            Assert.Contains(afterEntries, e => e.FileName == "fresh.txt");
        }
    }

    [Fact]
    public async Task Rejected_seek_write_after_16MiB_streaming_poisons_session_and_does_not_overwrite_existing_file()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var originalContent = Encoding.UTF8.GetBytes("precious-original-file-content");
            using (var ms = new MemoryStream(originalContent))
                await backend.PutFileAsync("important.bin", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "PoisonTest", cts.Token);

            // Overwrite with FileMode.Create and stream > 16 MiB into Pipe mode.
            var writeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.AlreadyExists, ops.CreateFile("\\important.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, writeInfo));

            const int chunkSize = 1024 * 1024;
            var chunk = new byte[chunkSize];
            Array.Fill(chunk, (byte)0xAB);
            for (var i = 0; i < 17; i++)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\important.bin", chunk, out var written, (long)i * chunkSize, writeInfo));
                Assert.Equal(chunkSize, written);
            }

            // Backward seek write in Pipe mode must fail AND poison the session.
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\important.bin", new byte[16], out _, 0, writeInfo));

            // Cleanup must abort without committing any corrupt partial file over the existing file.
            ops.Cleanup("\\important.bin", writeInfo);
            ops.CloseFile("\\important.bin", writeInfo);

            using var verifyMs = new MemoryStream();
            await backend.ReadFileAsync("important.bin", verifyMs);
            Assert.Equal(originalContent, verifyMs.ToArray());
        }
    }

    [Fact]
    public async Task PagingIo_write_past_EOF_does_not_extend_file_length_with_trailing_zeros()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var initial = Encoding.UTF8.GetBytes("exact-12-len");
            using (var ms = new MemoryStream(initial))
                await backend.PutFileAsync("paging.txt", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "PagingIoTest", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\paging.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

            // Simulate a 4 KiB memory-mapped PagingIo flush starting at offset 0 (spanning past the 12-byte EOF).
            var page = new byte[4096];
            Encoding.UTF8.GetBytes("PATCH-12-len").CopyTo(page, 0);
            info.PagingIo = true;
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\paging.txt", page, out var written, 0, info));
            Assert.Equal(initial.Length, written);

            // A second PagingIo write completely past EOF must write 0 bytes and never grow the file.
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\paging.txt", new byte[4096], out var pastWritten, 4096, info));
            Assert.Equal(0, pastWritten);

            info.PagingIo = false;
            ops.Cleanup("\\paging.txt", info);
            ops.CloseFile("\\paging.txt", info);

            using var verifyMs = new MemoryStream();
            await backend.ReadFileAsync("paging.txt", verifyMs);
            Assert.Equal(initial.Length, verifyMs.Length);
            Assert.Equal("PATCH-12-len", Encoding.UTF8.GetString(verifyMs.ToArray()));
        }
    }

    [Fact]
    public async Task Nfd_japanese_filename_normalizes_to_nfc_and_SetFileTime_preserves_LastWriteTimeUtc()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "NfcTimeTest", cts.Token);

            var nfdName = "\\" + "が.txt".Normalize(NormalizationForm.FormD);
            var nfcName = "\\" + "が.txt".Normalize(NormalizationForm.FormC);
            var payload = Encoding.UTF8.GetBytes("日本語NFCテスト");
            var expectedTime = new DateTime(2024, 5, 17, 9, 30, 45, DateTimeKind.Utc);

            var writeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile(nfdName, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, writeInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile(nfdName, payload, out var written, 0, writeInfo));
            Assert.Equal(payload.Length, written);
            Assert.Equal(DokanResult.Success, ops.SetFileTime(nfdName, expectedTime, expectedTime, expectedTime, writeInfo));
            ops.Cleanup(nfdName, writeInfo);
            ops.CloseFile(nfdName, writeInfo);

            // Immediately read back using NFC path.
            var readInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile(nfcName, DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
            var readBuf = new byte[payload.Length];
            Assert.Equal(DokanResult.Success, ops.ReadFile(nfcName, readBuf, out var read, 0, readInfo));
            Assert.Equal(payload.Length, read);
            Assert.Equal(payload, readBuf);
            ops.Cleanup(nfcName, readInfo);
            ops.CloseFile(nfcName, readInfo);

            // Verify vault entry preserved LastWriteTimeUtc (within 2s filesystem timestamp granularity).
            var entry = await backend.CurrentFileAsync("が.txt".Normalize(NormalizationForm.FormC));
            Assert.NotNull(entry);
            Assert.True(Math.Abs((entry!.ModifiedUtc.UtcDateTime - expectedTime).TotalSeconds) <= 2,
                $"Expected LastWriteTimeUtc ~{expectedTime:O}, got {entry.ModifiedUtc.UtcDateTime:O}");
        }
    }

    [Fact]
    public async Task Presized_CopyFileEx_write_returns_upload_error_directly_from_final_WriteFile()
    {
        var (inner, _) = CreateTestBackend();
        var failingBackend = new FailingStreamUploadBackend(inner, failAfterBytes: 1024);
        await using (failingBackend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(failingBackend, "CutPasteSafetyTest", cts.Token);

            const int fileSize = 64 * 1024;
            var payload = new byte[fileSize];
            RandomNumberGenerator.Fill(payload);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\cut-paste.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\cut-paste.bin", fileSize, info));

            // First half succeeds; final WriteFile reaches DeclaredEndOfFile -> eager commit runs and returns real error directly!
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\cut-paste.bin", payload[..(fileSize / 2)], out _, 0, info));
            var finalStatus = ops.WriteFile("\\cut-paste.bin", payload[(fileSize / 2)..], out _, fileSize / 2, info);
            Assert.NotEqual(DokanResult.Success, finalStatus);

            ops.Cleanup("\\cut-paste.bin", info);
            ops.CloseFile("\\cut-paste.bin", info);
        }
    }

    private sealed class CloudPresenceTestHandler : HttpMessageHandler
    {
        public bool ReturnNotFound;
        public bool Trashed;
        public bool HasVaultMarker = true;
        public bool FailTransiently;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailTransiently)
                throw new HttpRequestException("Simulated transient offline failure.");
            var url = request.RequestUri!.ToString();
            if (url.Contains("/files/vault-folder-id?", StringComparison.Ordinal))
            {
                if (ReturnNotFound)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"error":{"message":"File not found"}}""", Encoding.UTF8, "application/json")
                    });
                var json = $$"""{"id":"vault-folder-id","name":"MyVault","mimeType":"application/vnd.google-apps.folder","trashed":{{(Trashed ? "true" : "false")}}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            if (url.Contains("/files?q=", StringComparison.Ordinal))
            {
                var filesJson = HasVaultMarker
                    ? """{"files":[{"id":"m1","name":"vault.cryptomator","mimeType":"application/octet-stream","size":"128","trashed":false}]}"""
                    : """{"files":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(filesJson, Encoding.UTF8, "application/json")
                });
            }
            throw new InvalidOperationException("Unexpected Drive API request: " + url);
        }
    }

    [Fact]
    public async Task VaultCloudStatus_detects_trashed_and_missing_vaults_updates_VaultState_and_recovers_on_restore()
    {
        var handler = new CloudPresenceTestHandler { Trashed = true };
        var api = new DriveApi(_ => Task.FromResult("token"), handler) { RetryDelay = TimeSpan.FromMilliseconds(1) };

        VaultCloudStatus.ResetForTesting();
        try
        {
            // 1. Trashed folder -> InTrash
            Assert.Equal(VaultCloudPresence.InTrash, await VaultCloudStatus.ProbeAsync(api, "vault-folder-id"));
            // 2. Permanently deleted (404) -> Missing
            handler.ReturnNotFound = true;
            Assert.Equal(VaultCloudPresence.Missing, await VaultCloudStatus.ProbeAsync(api, "vault-folder-id"));
            // 3. Restored from Trash -> Available
            handler.ReturnNotFound = false;
            handler.Trashed = false;
            Assert.Equal(VaultCloudPresence.Available, await VaultCloudStatus.ProbeAsync(api, "vault-folder-id"));

            // 4. Verify VaultState UI exits infinite connecting spinner for InTrash & Missing, disables Unlock/Open,
            //    keeps Settings enabled, and recovers when Available.
            var vaultDir = Path.Combine(_root, "cloud-status-vault");
            Directory.CreateDirectory(vaultDir);
            var location = VaultStorage.GoogleDrivePrefix + "cloud-status-" + Guid.NewGuid().ToString("N");
            VaultStorage.Register(new WindowPagesTests.DriveFolder(location, vaultDir));
            var vault = new VaultProfile
            {
                Id = "cloud-status-1",
                Name = "TrashTestVault",
                EncryptedFolder = location,
                DrivePath = "/My Drive/TrashTestVault",
                ExplorerSync = true,
                SyncFolder = Path.Combine(_root, "explorer", "TrashTestVault")
            };

            AppSettings.PathForTesting.Value = Path.Combine(_root, "cloud-status-settings.json");
            new AppSettings { Vaults = [vault] }.Save();
            Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
            StoreLicense.LicensedForTesting.Value = true;

            try
            {
                OnSta(() =>
                {
                    Loc.SetForTesting(Loc.Source);
                    VaultCloudStatus.Set(vault.Id, VaultCloudPresence.InTrash);
                    var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                    try
                    {
                        window.Refresh();
                        var textInTrash = CollectText(window);
                        Assert.Contains("Google ドライブのごみ箱にあります", textInTrash);
                        Assert.DoesNotContain("Google ドライブに接続しています…", textInTrash);

                        var openPlainDriveBtn = FindButtonByText(window, Loc.T("PlainDriveで開く"));
                        var openBtn = FindButtonByText(window, Loc.T("エクスプローラーで開く"));
                        var settingsBtn = FindButtonByText(window, Loc.T("設定"));
                        Assert.Null(FindButtonByText(window, Loc.T("接続する")));
                        Assert.Null(FindButtonByText(window, Loc.T("切断（一時非表示）")));
                        Assert.NotNull(openPlainDriveBtn);
                        Assert.NotNull(openBtn);
                        Assert.NotNull(settingsBtn);
                        Assert.False(openPlainDriveBtn!.IsEnabled);
                        Assert.False(openBtn!.IsEnabled);
                        Assert.True(settingsBtn!.IsEnabled);

                        // Missing -> red status message.
                        VaultCloudStatus.Set(vault.Id, VaultCloudPresence.Missing);
                        WaitForDispatcherCondition(() => CollectText(window).Contains("Google ドライブにフォルダーが見つかりません"), TimeSpan.FromSeconds(5));

                        // Restored -> recovers back to normal connected state (not InTrash/Missing).
                        VaultCloudStatus.Set(vault.Id, VaultCloudPresence.Available);
                        WaitForDispatcherCondition(() => !CollectText(window).Contains("Google ドライブにフォルダーが見つかりません"), TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        window.AllowClose = true;
                        window.Close();
                    }
                });
            }
            finally
            {
                StoreLicense.LicensedForTesting.Value = null;
                Google.GoogleAccount.SignedInForTesting.Value = null;
                AppSettings.PathForTesting.Value = null;
                Loc.SetForTesting(Loc.Source);
            }
        }
        finally
        {
            VaultCloudStatus.ResetForTesting();
        }
    }

    // ---------------------------------------------------------------- Round-2 Red-Team regression tests

    private sealed class FailOncePutBackend(IVaultBackend inner) : IVaultBackend
    {
        private int _putCalls;
        public int PutCalls => Volatile.Read(ref _putCalls);
        public int FailCount { get; set; } = 1;

        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => PutVersionAsync(vaultPath, plaintext, expected, null, cancellationToken);

        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _putCalls) <= FailCount)
                throw new IOException("Simulated transient upload failure.");
            await inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken).ConfigureAwait(false);
        }

        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default) => inner.ChangedDirectoriesAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task SameHandle_MoveFile_after_FlushFileBuffers_and_EagerCommit_renames_in_vault()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveAfterCommit", cts.Token);

            // 1. FlushFileBuffers followed by same-handle MoveFile (.tmp -> final.txt)
            var payload1 = Encoding.UTF8.GetBytes("saved via flush then rename");
            var info1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info1));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft.tmp", payload1, out var w1, 0, info1));
            Assert.Equal(payload1.Length, w1);
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\draft.tmp", info1));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\draft.tmp", "\\final.txt", replace: false, info1));
            ops.Cleanup("\\final.txt", info1);
            ops.CloseFile("\\final.txt", info1);

            Assert.Null(await backend.CurrentFileAsync("draft.tmp"));
            Assert.NotNull(await backend.CurrentFileAsync("final.txt"));
            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("final.txt", ms);
                Assert.Equal(payload1, ms.ToArray());
            }

            // 2. Eager Commit (SetEndOfFile + final WriteFile) followed by same-handle MoveFile replacing final.txt
            var payload2 = Encoding.UTF8.GetBytes("saved via eager commit then atomic replace!");
            var info2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\eager.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info2));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\eager.tmp", payload2.Length, info2));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\eager.tmp", payload2, out var w2, 0, info2));
            Assert.Equal(payload2.Length, w2);
            // Already committed eagerly into vault under eager.tmp -> MoveFile must perform server-side ReplaceAsync!
            Assert.NotNull(await backend.CurrentFileAsync("eager.tmp"));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\eager.tmp", "\\final.txt", replace: true, info2));
            ops.Cleanup("\\final.txt", info2);
            ops.CloseFile("\\final.txt", info2);

            Assert.Null(await backend.CurrentFileAsync("eager.tmp"));
            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("final.txt", ms);
                Assert.Equal(payload2, ms.ToArray());
            }
        }
    }

    [Fact]
    public async Task EagerCommit_followed_by_DeletePending_on_Cleanup_deletes_new_and_overwritten_files()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var seed = new MemoryStream("original content"u8.ToArray()))
                await backend.PutFileAsync("existing.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "DeleteAfterEager", cts.Token);

            // 1. Brand-new file eager-committed then cancelled with DeletePending = true
            var newData = Encoding.UTF8.GetBytes("brand new eager payload");
            var newInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\brandnew.txt", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, newInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\brandnew.txt", newData.Length, newInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\brandnew.txt", newData, out _, 0, newInfo));
            Assert.NotNull(await backend.CurrentFileAsync("brandnew.txt"));
            newInfo.DeletePending = true;
            ops.Cleanup("\\brandnew.txt", newInfo);
            ops.CloseFile("\\brandnew.txt", newInfo);
            Assert.Null(await backend.CurrentFileAsync("brandnew.txt"));

            // 2. Overwritten existing file eager-committed (new revision) then deleted with DeletePending = true
            var overwriteData = Encoding.UTF8.GetBytes("overwritten eager payload with different length");
            var overInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.AlreadyExists, ops.CreateFile("\\existing.txt", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, overInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\existing.txt", overwriteData.Length, overInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\existing.txt", overwriteData, out _, 0, overInfo));
            Assert.Equal(overwriteData.Length, (await backend.CurrentFileAsync("existing.txt"))!.PlaintextSize);
            overInfo.DeletePending = true;
            ops.Cleanup("\\existing.txt", overInfo);
            ops.CloseFile("\\existing.txt", overInfo);
            Assert.Null(await backend.CurrentFileAsync("existing.txt"));
        }
    }

    [Fact]
    public async Task FlushFileBuffers_transient_failure_allows_retry_supports_readback_and_clears_HasActiveWrites()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new FailOncePutBackend(inner) { FailCount = 1 };
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "FlushRetry", cts.Token);

            var data = Encoding.UTF8.GetBytes("retryable flushed content");
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\retry.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\retry.txt", data, out var written, 0, info));
            Assert.Equal(data.Length, written);
            Assert.True(ops.HasActiveWrites);

            // First FlushFileBuffers fails transiently -> must keep session dirty so retry works.
            Assert.Equal(DokanResult.Error, ops.FlushFileBuffers("\\retry.txt", info));
            Assert.Equal(1, backend.PutCalls);
            Assert.Null(await backend.CurrentFileAsync("retry.txt"));
            Assert.True(ops.HasActiveWrites);

            // Second FlushFileBuffers retries and succeeds -> HasActiveWrites drops to false while handle is still open.
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\retry.txt", info));
            Assert.Equal(2, backend.PutCalls);
            Assert.False(ops.HasActiveWrites);

            // Read-back on the same handle after FlushFileBuffers must return the written bytes (not 0-byte EOF).
            var readBuf = new byte[data.Length];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\retry.txt", readBuf, out var nRead, 0, info));
            Assert.Equal(data.Length, nRead);
            Assert.Equal(data, readBuf);

            ops.Cleanup("\\retry.txt", info);
            ops.CloseFile("\\retry.txt", info);

            using var verify = new MemoryStream();
            await backend.ReadFileAsync("retry.txt", verify);
            Assert.Equal(data, verify.ToArray());
        }
    }

    [Fact]
    public async Task EagerCommit_followed_by_SetFileTime_persists_timestamp_for_RAM_and_Streaming_files()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "SetFileTimeAfterEager", cts.Token);

            // 1. <= 16 MiB RAM file: SetEndOfFile -> WriteFile (eager commit) -> SetFileTime -> Cleanup
            var targetRamUtc = new DateTime(2023, 7, 14, 9, 25, 30, DateTimeKind.Utc);
            var ramBytes = RandomNumberGenerator.GetBytes(64 * 1024);
            var ramInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ram-ts.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, ramInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\ram-ts.bin", ramBytes.Length, ramInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ram-ts.bin", ramBytes, out _, 0, ramInfo));
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\ram-ts.bin", null, null, targetRamUtc, ramInfo));
            ops.Cleanup("\\ram-ts.bin", ramInfo);
            ops.CloseFile("\\ram-ts.bin", ramInfo);

            var savedRam = await backend.CurrentFileAsync("ram-ts.bin");
            Assert.NotNull(savedRam);
            Assert.True(Math.Abs((savedRam!.ModifiedUtc.UtcDateTime - targetRamUtc).TotalSeconds) < 1.0,
                $"Expected RAM file timestamp {targetRamUtc:O}, got {savedRam.ModifiedUtc.UtcDateTime:O}");

            // 2. > 16 MiB streaming file: SetEndOfFile -> WriteFile chunks (eager commit on final chunk) -> SetFileTime -> Cleanup
            var targetStreamUtc = new DateTime(2022, 11, 3, 18, 42, 10, DateTimeKind.Utc);
            const int totalStreamLen = 17 * 1024 * 1024;
            var chunk = new byte[1024 * 1024];
            RandomNumberGenerator.Fill(chunk);
            var streamInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\stream-ts.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, streamInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\stream-ts.bin", totalStreamLen, streamInfo));
            for (long pos = 0; pos < totalStreamLen; pos += chunk.Length)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\stream-ts.bin", chunk, out var w, pos, streamInfo));
                Assert.Equal(chunk.Length, w);
            }
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\stream-ts.bin", null, null, targetStreamUtc, streamInfo));
            ops.Cleanup("\\stream-ts.bin", streamInfo);
            ops.CloseFile("\\stream-ts.bin", streamInfo);

            var savedStream = await backend.CurrentFileAsync("stream-ts.bin");
            Assert.NotNull(savedStream);
            Assert.Equal(totalStreamLen, savedStream!.PlaintextSize);
            Assert.True(Math.Abs((savedStream.ModifiedUtc.UtcDateTime - targetStreamUtc).TotalSeconds) < 1.0,
                $"Expected streaming file timestamp {targetStreamUtc:O}, got {savedStream.ModifiedUtc.UtcDateTime:O}");
        }
    }

    [Fact]
    public async Task SingleThread_five_concurrent_streaming_writes_fails_fast_with_InsufficientResources_instead_of_deadlocking()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "StreamingSlotStall", cts.Token)
            {
                StreamingStallTimeoutMs = 250
            };

            const long largeSize = 18L * 1024 * 1024;
            var firstChunk = new byte[64 * 1024];
            var infos = new List<(string Path, FakeFileInfo Info)>();
            try
            {
                // Claim all 4 streaming slots on a single thread and leave them open/idle.
                for (var i = 0; i < 4; i++)
                {
                    var path = $"\\stream-{i}.bin";
                    var info = new FakeFileInfo();
                    Assert.Equal(DokanResult.Success, ops.CreateFile(path, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
                    infos.Add((path, info));
                    Assert.Equal(DokanResult.Success, ops.SetEndOfFile(path, largeSize, info));
                    Assert.Equal(DokanResult.Success, ops.WriteFile(path, firstChunk, out var written, 0, info));
                    Assert.Equal(firstChunk.Length, written);
                }

                // 5th streaming write must fail with STATUS_INSUFFICIENT_RESOURCES well within 2 seconds instead of hanging.
                var fifthPath = "\\stream-4.bin";
                var fifthInfo = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile(fifthPath, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, fifthInfo));
                infos.Add((fifthPath, fifthInfo));
                Assert.Equal(DokanResult.Success, ops.SetEndOfFile(fifthPath, largeSize, fifthInfo));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var fifthStatus = ops.WriteFile(fifthPath, firstChunk, out _, 0, fifthInfo);
                sw.Stop();

                Assert.Equal(VaultDokanOperations.StatusInsufficientResources, fifthStatus);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast stall failure < 2s, took {sw.Elapsed.TotalMilliseconds:F0} ms.");
            }
            finally
            {
                foreach (var (path, info) in infos)
                {
                    info.DeletePending = true;
                    ops.Cleanup(path, info);
                    ops.CloseFile(path, info);
                }
            }
        }
    }

    [Fact]
    public async Task VaultCloudStatus_recovers_locked_trashed_vault_preserves_state_on_transient_error_and_isolates_scopes()
    {
        var handler = new CloudPresenceTestHandler { Trashed = true };
        var authDir = Path.Combine(_root, "cloud-scope-auth");
        Directory.CreateDirectory(authDir);
        var clientFile = Path.Combine(authDir, "google-client.json");
        File.WriteAllText(clientFile, """{"installed":{"client_id":"client-1","client_secret":"secret-1","project_id":"test"}}""");

        var prevClient = GoogleAuth.ClientFileForTesting.Value;
        var prevToken = GoogleAuth.TokenFileForTesting.Value;
        var prevSettings = AppSettings.PathForTesting.Value;
        GoogleAuth.ClientFileForTesting.Value = clientFile;
        GoogleAuth.TokenFileForTesting.Value = Path.Combine(authDir, "google-token.bin");
        AppSettings.PathForTesting.Value = Path.Combine(authDir, "settings.json");

        VaultCloudStatus.ResetForTesting();
        try
        {
            var registry = new GoogleAccountRegistry(Path.Combine(authDir, "accounts"), null, handler)
            {
                DriveCheckForTesting = (_, _) => Task.CompletedTask
            };
            var sessionA = (await registry.CommitSignInAsync(new GoogleSignInRequest(),
                new GoogleSignInCandidate("a@example.com", "sub-a", "client-1", "access-a", "refresh-a", 3600), CancellationToken.None)).Session;
            var sessionB = (await registry.CommitSignInAsync(new GoogleSignInRequest(),
                new GoogleSignInCandidate("b@example.com", "sub-b", "client-1", "access-b", "refresh-b", 3600), CancellationToken.None)).Session;

            var scopeA = VaultCloudStatus.AccountScope(sessionA);
            var scopeB = VaultCloudStatus.AccountScope(sessionB);

            var vault = new VaultProfile
            {
                Id = "scoped-vault-1",
                Name = "ScopedVault",
                EncryptedFolder = VaultStorage.GoogleDrivePrefix + "vault-folder-id",
                DrivePath = "/My Drive/ScopedVault",
                AccountEmail = "a@example.com",
                AccountSub = "sub-a"
            };
            new AppSettings { Vaults = [vault] }.Save();

            // 1. Trashed folder -> recorded as InTrash under scopeA.
            Assert.Equal(VaultCloudPresence.InTrash, await VaultCloudStatus.ProbeAndRecordAsync(vault, sessionA));
            Assert.Equal(VaultCloudPresence.InTrash, VaultCloudStatus.For(vault, scopeA));
            Assert.True(VaultCloudStatus.NeedsProbe(vault, scopeA, TimeSpan.Zero));

            // 2. Scope mismatch (different account or different EncryptedFolder) -> Unknown, never bleeds stale state.
            Assert.Equal(VaultCloudPresence.Unknown, VaultCloudStatus.For(vault, scopeB));
            Assert.Equal(VaultCloudPresence.Unknown, VaultCloudStatus.For(vault with { EncryptedFolder = VaultStorage.GoogleDrivePrefix + "other-folder" }, scopeA));

            // 3. Transient network error -> returns Unknown but MUST NOT clobber confirmed InTrash state!
            handler.FailTransiently = true;
            Assert.Equal(VaultCloudPresence.Unknown, await VaultCloudStatus.ProbeAndRecordAsync(vault, sessionA));
            Assert.Equal(VaultCloudPresence.InTrash, VaultCloudStatus.For(vault, scopeA));
            Assert.Equal(VaultCloudPresence.Unknown, await VaultCloudStatus.ProbeFolderAndRecordAsync(vault, sessionA));
            Assert.Equal(VaultCloudPresence.InTrash, VaultCloudStatus.For(vault, scopeA));

            // 4. Restored from Trash -> ProbeAndRecordAsync recovers to Available, NeedsProbe becomes false.
            handler.FailTransiently = false;
            handler.Trashed = false;
            Assert.Equal(VaultCloudPresence.Available, await VaultCloudStatus.ProbeAndRecordAsync(vault, sessionA));
            Assert.Equal(VaultCloudPresence.Available, VaultCloudStatus.For(vault, scopeA));
            Assert.False(VaultCloudStatus.NeedsProbe(vault, scopeA, TimeSpan.Zero));

            // 5. Vault removed from AppSettings -> subsequent stale probe does not record for removed vault.
            VaultCloudStatus.Clear(vault.Id);
            new AppSettings { Vaults = [] }.Save();
            handler.Trashed = true;
            Assert.Equal(VaultCloudPresence.InTrash, await VaultCloudStatus.ProbeAndRecordAsync(vault, sessionA));
            Assert.Equal(VaultCloudPresence.Unknown, VaultCloudStatus.For(vault, scopeA));
        }
        finally
        {
            VaultCloudStatus.ResetForTesting();
            GoogleAuth.ClientFileForTesting.Value = prevClient;
            GoogleAuth.TokenFileForTesting.Value = prevToken;
            AppSettings.PathForTesting.Value = prevSettings;
        }
    }

    // ---------------------------------------------------------------- Round-3 Red-Team regression tests

    [Fact]
    public async Task PostCommit_SetEndOfFile_sameSize_and_unsupported_seek_never_delete_committed_files()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "PostCommitDurability", cts.Token);

            // 1. Brand-new > 16 MiB eager-committed file: SetEndOfFile(sameLength) -> Success; unsupported non-zero resize -> NotImplemented without faulting; Cleanup preserves file.
            const int largeLen = 17 * 1024 * 1024;
            var chunk = new byte[1024 * 1024];
            RandomNumberGenerator.Fill(chunk);
            var streamInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\large-eager.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, streamInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\large-eager.bin", largeLen, streamInfo));
            for (long pos = 0; pos < largeLen; pos += chunk.Length)
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\large-eager.bin", chunk, out _, pos, streamInfo));

            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\large-eager.bin", largeLen, streamInfo));
            // Unsupported non-zero resize on > 16 MiB clean handle returns NotImplemented without poisoning handle.
            Assert.Equal(DokanResult.NotImplemented, ops.SetEndOfFile("\\large-eager.bin", largeLen - 1024, streamInfo));
            // ReadFile on the same handle still works because the clean handle was NOT poisoned!
            var probeBuf = new byte[128];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\large-eager.bin", probeBuf, out var probeRead, 0, streamInfo));
            Assert.Equal(probeBuf.Length, probeRead);
            Assert.Equal(chunk[..probeBuf.Length], probeBuf);

            ops.Cleanup("\\large-eager.bin", streamInfo);
            ops.CloseFile("\\large-eager.bin", streamInfo);

            var savedLarge = await backend.CurrentFileAsync("large-eager.bin");
            Assert.NotNull(savedLarge);
            Assert.Equal(largeLen, savedLarge!.PlaintextSize);

            // 2. Brand-new FlushFileBuffers-committed file receiving unsupported > 16 MiB seek write must survive Cleanup.
            var flushPayload = Encoding.UTF8.GetBytes("committed before unsupported seek write");
            var flushInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\flushed.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, flushInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\flushed.txt", flushPayload, out _, 0, flushInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\flushed.txt", flushInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\flushed.txt", new byte[64], out _, 20L * 1024 * 1024, flushInfo));
            ops.Cleanup("\\flushed.txt", flushInfo);
            ops.CloseFile("\\flushed.txt", flushInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("flushed.txt", ms);
                Assert.Equal(flushPayload, ms.ToArray());
            }

            // 3. Brand-new file committed + MoveFile(replace: true) over existing target, then unsupported seek write -> target survives Cleanup!
            using (var seed = new MemoryStream("previous target"u8.ToArray()))
                await backend.PutFileAsync("replaced-target.txt", seed);
            ops.InvalidateDirectory("");
            var replacementPayload = Encoding.UTF8.GetBytes("newly replaced content");
            var replaceInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\replace.tmp", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, replaceInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\replace.tmp", replacementPayload, out _, 0, replaceInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\replace.tmp", replaceInfo));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\replace.tmp", "\\replaced-target.txt", replace: true, replaceInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\replaced-target.txt", new byte[64], out _, 20L * 1024 * 1024, replaceInfo));
            ops.Cleanup("\\replaced-target.txt", replaceInfo);
            ops.CloseFile("\\replaced-target.txt", replaceInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("replaced-target.txt", ms);
                Assert.Equal(replacementPayload, ms.ToArray());
            }
        }
    }

    [Fact]
    public async Task PostStreamingCommit_zero_length_truncation_via_SetEndOfFile_and_SetAllocationSize_commits_empty_file()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ZeroTruncateAfterStream", cts.Token);

            const int largeLen = 17 * 1024 * 1024;
            var chunk = new byte[1024 * 1024];
            RandomNumberGenerator.Fill(chunk);

            // 1. Streaming eager commit -> SetEndOfFile(0) -> Cleanup
            var eofInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\trunc-eof.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, eofInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\trunc-eof.bin", largeLen, eofInfo));
            for (long pos = 0; pos < largeLen; pos += chunk.Length)
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\trunc-eof.bin", chunk, out _, pos, eofInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\trunc-eof.bin", 0, eofInfo));
            ops.Cleanup("\\trunc-eof.bin", eofInfo);
            ops.CloseFile("\\trunc-eof.bin", eofInfo);

            var eofEntry = await backend.CurrentFileAsync("trunc-eof.bin");
            Assert.NotNull(eofEntry);
            Assert.Equal(0, eofEntry!.PlaintextSize);

            // 2. Streaming eager commit -> SetAllocationSize(0) -> Cleanup
            var allocInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\trunc-alloc.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, allocInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\trunc-alloc.bin", largeLen, allocInfo));
            for (long pos = 0; pos < largeLen; pos += chunk.Length)
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\trunc-alloc.bin", chunk, out _, pos, allocInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\trunc-alloc.bin", 0, allocInfo));
            ops.Cleanup("\\trunc-alloc.bin", allocInfo);
            ops.CloseFile("\\trunc-alloc.bin", allocInfo);

            var allocEntry = await backend.CurrentFileAsync("trunc-alloc.bin");
            Assert.NotNull(allocEntry);
            Assert.Equal(0, allocEntry!.PlaintextSize);
        }
    }

    [Fact]
    public async Task TwoStep_uncommitted_MoveFile_from_existing_replace_to_new_target_resets_expectedEntry()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var existingContent = Encoding.UTF8.GetBytes("untouched existing file");
            using (var seed = new MemoryStream(existingContent))
                await backend.PutFileAsync("existing.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "TwoStepMove", cts.Token);

            var newContent = Encoding.UTF8.GetBytes("brand new final content");
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.tmp", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\a.tmp", newContent, out _, 0, info));
            // Step 1: rename over existing.txt with replace: true immediately commits existing.txt in the vault.
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\a.tmp", "\\existing.txt", replace: true, info));
            // Step 2: rename to non-existent final.txt moves existing.txt -> final.txt on the server (old existing.txt does NOT resurrect).
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\existing.txt", "\\final.txt", replace: false, info));
            ops.Cleanup("\\final.txt", info);
            ops.CloseFile("\\final.txt", info);

            Assert.Null(await backend.CurrentFileAsync("a.tmp"));
            Assert.Null(await backend.CurrentFileAsync("existing.txt"));
            using (var msFinal = new MemoryStream())
            {
                await backend.ReadFileAsync("final.txt", msFinal);
                Assert.Equal(newContent, msFinal.ToArray());
            }
        }
    }

    [Fact]
    public async Task Remote_modification_causes_preload_WriteFile_and_SetFileTime_to_return_SharingViolation()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var v1 = Encoding.UTF8.GetBytes("version-1-payload");
            var v2 = Encoding.UTF8.GetBytes("version-2-payload-remote");
            using (var seed = new MemoryStream(v1))
                await backend.PutFileAsync("conflict.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "RemoteConflict", cts.Token);

            // Open handle 1 for in-place write (captures v1 revision, not preloaded yet).
            var writeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\conflict.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, writeInfo));
            // Open handle 2 for SetFileTime (captures v1 revision).
            var timeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\conflict.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, timeInfo));

            // Remote client updates conflict.txt to v2!
            using (var remoteUpdate = new MemoryStream(v2))
                await backend.PutFileAsync("conflict.txt", remoteUpdate);

            // Handle 1 preload write must fail with SharingViolation (Contract C) instead of stitching v1 + v2.
            Assert.Equal(DokanResult.SharingViolation, ops.WriteFile("\\conflict.txt", "PATCH"u8.ToArray(), out _, 0, writeInfo));
            ops.Cleanup("\\conflict.txt", writeInfo);
            ops.CloseFile("\\conflict.txt", writeInfo);

            // Handle 2 SetFileTime must explicitly report SharingViolation on remote version conflict!
            var wantTime = new DateTime(2023, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Assert.Equal(DokanResult.SharingViolation, ops.SetFileTime("\\conflict.txt", null, null, wantTime, timeInfo));
            ops.Cleanup("\\conflict.txt", timeInfo);
            ops.CloseFile("\\conflict.txt", timeInfo);

            // Remote v2 content must be completely intact.
            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("conflict.txt", ms);
                Assert.Equal(v2, ms.ToArray());
            }

            // SetFileTime on a file deleted remotely must return FileNotFound!
            var delTimeInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\conflict.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, delTimeInfo));
            await backend.DeleteAsync("conflict.txt");
            Assert.Equal(DokanResult.FileNotFound, ops.SetFileTime("\\conflict.txt", null, null, wantTime, delTimeInfo));
            ops.Cleanup("\\conflict.txt", delTimeInfo);
            ops.CloseFile("\\conflict.txt", delTimeInfo);
        }
    }

    private sealed class SlowStreamingPutBackend(IVaultBackend inner, int delayMs) : IVaultBackend
    {
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => PutVersionAsync(vaultPath, plaintext, expected, null, cancellationToken);

        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            await inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken).ConfigureAwait(false);
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }

        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default) => inner.ChangedDirectoriesAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task SlowNetwork_five_concurrent_streaming_uploads_wait_for_active_pushers_without_false_stall_timeout()
    {
        var (inner, _) = CreateTestBackend();
        // Each streaming commit takes 600ms (> StreamingStallTimeoutMs = 150ms) after reading the pipe.
        var slowBackend = new SlowStreamingPutBackend(inner, delayMs: 600);
        await using (slowBackend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(slowBackend, "SlowNetworkStream", cts.Token)
            {
                StreamingStallTimeoutMs = 150
            };

            const int fileLen = 17 * 1024 * 1024;
            var chunk = new byte[1024 * 1024];
            RandomNumberGenerator.Fill(chunk);

            // Launch 5 parallel streaming uploads (> 4 slots) simultaneously.
            var tasks = Enumerable.Range(0, 5).Select(i => Task.Run(() =>
            {
                var path = $"\\slow-{i}.bin";
                var info = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile(path, DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
                Assert.Equal(DokanResult.Success, ops.SetEndOfFile(path, fileLen, info));
                for (long pos = 0; pos < fileLen; pos += chunk.Length)
                    Assert.Equal(DokanResult.Success, ops.WriteFile(path, chunk, out _, pos, info));
                ops.Cleanup(path, info);
                ops.CloseFile(path, info);
            })).ToArray();

            await Task.WhenAll(tasks);

            for (var i = 0; i < 5; i++)
            {
                var entry = await slowBackend.CurrentFileAsync($"slow-{i}.bin");
                Assert.NotNull(entry);
                Assert.Equal(fileLen, entry!.PlaintextSize);
            }
        }
    }

    [Fact]
    public async Task SetAllocationSize_over_16MiB_shrink_after_4GiB_SetEndOfFile_does_not_allocate_RAM_or_upload_zeros()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "AllocShrink4G", cts.Token);

            const long fourGiB = 4L * 1024 * 1024 * 1024;
            const long oneGiB = 1L * 1024 * 1024 * 1024;
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\huge-shrink.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\huge-shrink.bin", fourGiB, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\huge-shrink.bin", oneGiB, info));

            Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\huge-shrink.bin", out var fi, info));
            Assert.Equal(oneGiB, fi.Length);

            // Cleanup without writing the declared 1 GiB must abort cleanly instead of uploading 1 GiB of zeros.
            ops.Cleanup("\\huge-shrink.bin", info);
            ops.CloseFile("\\huge-shrink.bin", info);

            Assert.Null(await backend.CurrentFileAsync("huge-shrink.bin"));
        }
    }

    [Fact]
    public void VirtualUsb_root_integrates_with_ExplorerFolderOf_UploadChecks_and_ExplorerTargetOf()
    {
        var vault = new VaultProfile
        {
            Id = "usb-vault-1",
            Name = "USB Vault",
            EncryptedFolder = "googledrive:usb1",
            ExplorerSync = false,
            SyncFolder = "",
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vault.Id] = 'Z' };

            var rootMatch = VaultCatalog.ExplorerFolderOf([vault], @"Z:\");
            Assert.NotNull(rootMatch);
            Assert.Equal(vault.Id, rootMatch!.Value.Vault.Id);
            Assert.Equal("", rootMatch.Value.Destination);

            var nestedMatch = VaultCatalog.ExplorerFolderOf([vault], @"Z:\docs\a.pdf");
            Assert.NotNull(nestedMatch);
            Assert.Equal(vault.Id, nestedMatch!.Value.Vault.Id);
            Assert.Equal("docs/a.pdf", nestedMatch.Value.Destination);

            // Verify UploadChecks.SourceProblem and ExplorerTargetOf against a real drive root that exists on disk.
            var testDir = Path.Combine(_root, "usb-check", "docs");
            Directory.CreateDirectory(testDir);
            var testFile = Path.Combine(testDir, "a.pdf");
            File.WriteAllText(testFile, "secret");
            var driveLetter = Path.GetPathRoot(testFile)![0];

            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vault.Id] = driveLetter };

            var problem = UploadChecks.SourceProblem([testFile], [vault], out var provenOutside);
            Assert.NotNull(problem);
            Assert.False(provenOutside);
            Assert.Contains(vault.Name, problem!.Value.Message);

            var job = new TransferJob("upload", "", (_, _) => Task.CompletedTask, vaultId: vault.Id);
            var target = CryptDriveWindow.ExplorerTargetOf(job, [vault]);
            Assert.NotNull(target);
            Assert.Equal($"{char.ToUpperInvariant(driveLetter)}:\\", target!.Folder);
            Assert.Equal("", target.RelativePath);
        }
        finally
        {
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
        }
    }

    [Fact]
    public async Task CleanHandle_rejected_over_16MiB_seek_and_SetEndOfFile_do_not_poison_or_hold_activeWrites()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "CleanHandleReject", cts.Token);

            // 1. Committed handle receiving a rejected > 16 MiB seek write must NOT poison: SetFileTime still persists!
            var flushedPayload = Encoding.UTF8.GetBytes("flushed clean content");
            var flushInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\clean-seek.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, flushInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\clean-seek.txt", flushedPayload, out _, 0, flushInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\clean-seek.txt", flushInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\clean-seek.txt", new byte[64], out _, 20L * 1024 * 1024, flushInfo));

            var expectedUtc1 = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\clean-seek.txt", null, null, expectedUtc1, flushInfo));
            ops.Cleanup("\\clean-seek.txt", flushInfo);
            ops.CloseFile("\\clean-seek.txt", flushInfo);

            var entry1 = await backend.CurrentFileAsync("clean-seek.txt");
            Assert.NotNull(entry1);
            Assert.True(Math.Abs((entry1!.ModifiedUtc.UtcDateTime - expectedUtc1).TotalSeconds) < 2.0);

            // 2. Newly opened existing > 16 MiB file: rejected SetEndOfFile releases _activeWrites immediately and does NOT poison.
            const int largeLen = 17 * 1024 * 1024;
            var largeBytes = new byte[largeLen];
            RandomNumberGenerator.Fill(largeBytes);
            using (var seed = new MemoryStream(largeBytes))
                await backend.PutFileAsync("existing-large.bin", seed);
            ops.InvalidateDirectory("");

            var openInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\existing-large.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, openInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.SetEndOfFile("\\existing-large.bin", largeLen - 4096, openInfo));

            // Concurrent reader must NOT get SharingViolation because _activeWrites was released immediately!
            var readerInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\existing-large.bin", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readerInfo));
            var sample = new byte[64];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\existing-large.bin", sample, out var readCount, 0, readerInfo));
            Assert.Equal(64, readCount);
            Assert.Equal(largeBytes[..64], sample);
            ops.Cleanup("\\existing-large.bin", readerInfo);
            ops.CloseFile("\\existing-large.bin", readerInfo);

            // SetFileTime on the first handle still persists because it was never poisoned!
            var expectedUtc2 = new DateTime(2023, 11, 12, 13, 14, 15, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\existing-large.bin", null, null, expectedUtc2, openInfo));
            ops.Cleanup("\\existing-large.bin", openInfo);
            ops.CloseFile("\\existing-large.bin", openInfo);

            var entry2 = await backend.CurrentFileAsync("existing-large.bin");
            Assert.NotNull(entry2);
            Assert.True(Math.Abs((entry2!.ModifiedUtc.UtcDateTime - expectedUtc2).TotalSeconds) < 2.0);
        }
    }

    [Fact]
    public async Task MoveFile_blocks_directory_over_file_replace_and_succeeds_for_canonical_case_matching_path()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            await backend.AddDirectoryAsync("dir");
            var filePayload = Encoding.UTF8.GetBytes("precious file");
            using (var ms = new MemoryStream(filePayload))
                await backend.PutFileAsync("file.txt", ms);
            var helloPayload = Encoding.UTF8.GetBytes("canonical hello");
            using (var ms = new MemoryStream(helloPayload))
                await backend.PutFileAsync("hello.txt", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveGuards", cts.Token);

            // 1. Directory replacing an existing file must return AccessDenied and leave file.txt untouched.
            var dirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\dir", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
            Assert.Equal(DokanResult.AccessDenied, ops.MoveFile("\\dir", "\\file.txt", replace: true, dirInfo));
            ops.Cleanup("\\dir", dirInfo);
            ops.CloseFile("\\dir", dirInfo);

            using (var checkMs = new MemoryStream())
            {
                await backend.ReadFileAsync("file.txt", checkMs);
                Assert.Equal(filePayload, checkMs.ToArray());
            }

            // 2. MoveFile("\HELLO.TXT", "\hello.txt", replace: false) when vault already holds "hello.txt" succeeds as a no-op.
            var caseInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\HELLO.TXT", DokanFileAccess.Delete, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, caseInfo));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\HELLO.TXT", "\\hello.txt", replace: false, caseInfo));
            ops.Cleanup("\\hello.txt", caseInfo);
            ops.CloseFile("\\hello.txt", caseInfo);

            using (var helloMs = new MemoryStream())
            {
                await backend.ReadFileAsync("hello.txt", helloMs);
                Assert.Equal(helloPayload, helloMs.ToArray());
            }
        }
    }

    [Fact]
    public async Task SetAllocationSize_streaming_shrink_and_preallocatedHint_hygiene()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "AllocHygiene", cts.Token);

            // 1. Streaming SetAllocationSize shrink updates _declaredEndOfFile so Cleanup commits cleanly.
            const int declaredLen = 20 * 1024 * 1024;
            const int actualLen = 17 * 1024 * 1024;
            var streamInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shrink-stream.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, streamInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\shrink-stream.bin", declaredLen, streamInfo));

            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < chunk.Length; i++) chunk[i] = (byte)(i % 251);
            long writtenTotal = 0;
            while (writtenTotal < actualLen)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\shrink-stream.bin", chunk, out var n, writtenTotal, streamInfo));
                Assert.Equal(chunk.Length, n);
                writtenTotal += n;
            }

            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\shrink-stream.bin", actualLen, streamInfo));
            ops.Cleanup("\\shrink-stream.bin", streamInfo);
            ops.CloseFile("\\shrink-stream.bin", streamInfo);

            var shrunkEntry = await backend.CurrentFileAsync("shrink-stream.bin");
            Assert.NotNull(shrunkEntry);
            Assert.Equal(actualLen, shrunkEntry!.PlaintextSize);

            // 2. Rejected SetAllocationSize on existing > 16 MiB file never leaks _preallocatedHint; SetEndOfFile(0) + < 16 MiB seek write succeeds.
            var editInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shrink-stream.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, editInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.SetAllocationSize("\\shrink-stream.bin", actualLen - 4096, editInfo));

            // Concurrent reader succeeds immediately because _activeWrites was released and _preallocatedHint was NOT set.
            var readerInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shrink-stream.bin", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readerInfo));
            ops.Cleanup("\\shrink-stream.bin", readerInfo);
            ops.CloseFile("\\shrink-stream.bin", readerInfo);

            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\shrink-stream.bin", 0, editInfo));
            var tail = Encoding.UTF8.GetBytes("TAIL");
            var head = Encoding.UTF8.GetBytes("HEAD");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\shrink-stream.bin", tail, out var tailN, 4096, editInfo));
            Assert.Equal(tail.Length, tailN);
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\shrink-stream.bin", head, out var headN, 0, editInfo));
            Assert.Equal(head.Length, headN);
            ops.Cleanup("\\shrink-stream.bin", editInfo);
            ops.CloseFile("\\shrink-stream.bin", editInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("shrink-stream.bin", ms);
                var data = ms.ToArray();
                Assert.Equal(4096 + tail.Length, data.Length);
                Assert.Equal(head, data[..head.Length]);
                Assert.Equal(tail, data[4096..(4096 + tail.Length)]);
            }

            // 3. SetAllocationSize(> 16 MiB) on new empty file followed by SetEndOfFile(<= 16 MiB) clears _preallocatedHint.
            var resetHintInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\reset-hint.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, resetHintInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\reset-hint.bin", 20L * 1024 * 1024, resetHintInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\reset-hint.bin", 8192, resetHintInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\reset-hint.bin", tail, out _, 4096, resetHintInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\reset-hint.bin", head, out _, 0, resetHintInfo));
            ops.Cleanup("\\reset-hint.bin", resetHintInfo);
            ops.CloseFile("\\reset-hint.bin", resetHintInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("reset-hint.bin", ms);
                var data = ms.ToArray();
                Assert.Equal(8192, data.Length);
                Assert.Equal(head, data[..head.Length]);
                Assert.Equal(tail, data[4096..(4096 + tail.Length)]);
            }
        }
    }

    [Fact]
    public async Task Concurrent_SetFileTime_delegates_preSized_FlushFileBuffers_noop_and_nonEmpty_Ram_SetEndOfFile_rejected()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("initial-content")))
                await backend.PutFileAsync("shared.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ConcurrentAndPreSized", cts.Token);

            // 1. Concurrent attribute-only SetFileTime (H2) while H1 writes on local-folder vault must NOT cause StorageConflictException.
            var h1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shared.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1));
            var updatedBytes = Encoding.UTF8.GetBytes("updated-from-H1-payload");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\shared.txt", updatedBytes, out var written, 0, h1));
            Assert.Equal(updatedBytes.Length, written);

            var h2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shared.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));
            var targetUtc = new DateTime(2024, 3, 14, 15, 9, 26, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\shared.txt", null, null, targetUtc, h2));
            ops.Cleanup("\\shared.txt", h2);
            ops.CloseFile("\\shared.txt", h2);

            ops.Cleanup("\\shared.txt", h1);
            ops.CloseFile("\\shared.txt", h1);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("shared.txt", ms);
                Assert.Equal(updatedBytes, ms.ToArray());
            }
            var sharedEntry = await backend.CurrentFileAsync("shared.txt");
            Assert.NotNull(sharedEntry);
            Assert.True(Math.Abs((sharedEntry!.ModifiedUtc.UtcDateTime - targetUtc).TotalSeconds) < 2.0);

            // 2. No-op SetEndOfFile(sameLength) on a clean handle releases _activeWrites immediately.
            var noopHandle = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shared.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, noopHandle));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\shared.txt", updatedBytes.Length, noopHandle));
            var concurrentReader = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\shared.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, concurrentReader));
            ops.Cleanup("\\shared.txt", concurrentReader);
            ops.CloseFile("\\shared.txt", concurrentReader);
            ops.Cleanup("\\shared.txt", noopHandle);
            ops.CloseFile("\\shared.txt", noopHandle);

            // 3. Pre-sized 20 MiB FlushFileBuffers before writing bytes is a safe no-op returning Success without committing or poisoning.
            const int preSizedLen = 20 * 1024 * 1024;
            var preSizedInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\presized-flush.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, preSizedInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\presized-flush.bin", preSizedLen, preSizedInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\presized-flush.bin", preSizedInfo));
            Assert.Null(await backend.CurrentFileAsync("presized-flush.bin"));

            var oneMeg = new byte[1024 * 1024];
            for (var i = 0; i < oneMeg.Length; i++) oneMeg[i] = (byte)(i & 0xFF);
            for (long off = 0; off < preSizedLen; off += oneMeg.Length)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\presized-flush.bin", oneMeg, out var n, off, preSizedInfo));
                Assert.Equal(oneMeg.Length, n);
            }
            ops.Cleanup("\\presized-flush.bin", preSizedInfo);
            ops.CloseFile("\\presized-flush.bin", preSizedInfo);

            var preSizedEntry = await backend.CurrentFileAsync("presized-flush.bin");
            Assert.NotNull(preSizedEntry);
            Assert.Equal(preSizedLen, preSizedEntry!.PlaintextSize);

            // 4. SetEndOfFile(20 MiB) on non-empty RAM returns NotImplemented without poisoning, preserving the RAM edit.
            var ramInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ram-keep.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, ramInfo));
            var keepBytes = Encoding.UTF8.GetBytes("preserve-my-ram-edit");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ram-keep.txt", keepBytes, out _, 0, ramInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.SetEndOfFile("\\ram-keep.txt", preSizedLen, ramInfo));
            ops.Cleanup("\\ram-keep.txt", ramInfo);
            ops.CloseFile("\\ram-keep.txt", ramInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("ram-keep.txt", ms);
                Assert.Equal(keepBytes, ms.ToArray());
            }
        }
    }

    [Fact]
    public async Task VirtualUsb_FindFileInUse_VaultFilesInUse_and_VaultExplorerWindow_paths()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            await backend.AddDirectoryAsync("docs");
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("pdf-content")))
                await backend.PutFileAsync("docs/report.pdf", ms);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "UsbVault", cts.Token, vaultId: "v-usb-inuse");

            var vault = new VaultProfile
            {
                Id = "v-usb-inuse",
                Name = "UsbVault",
                EncryptedFolder = "googledrive:usb-inuse",
                DrivePath = "/My Drive/UsbVault",
                ExplorerSync = true,
                SyncFolder = "",
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };

            var prevExp = VaultCatalog.ExperimentalFeaturesForTesting.Value;
            var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
            var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
            var prevOps = DokanUsbDriveProvider.OperationsForTesting.Value;
            try
            {
                VaultCatalog.ExperimentalFeaturesForTesting.Value = true;
                DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
                DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vault.Id] = 'Z' };
                DokanUsbDriveProvider.OperationsForTesting.Value = new Dictionary<string, VaultDokanOperations> { [vault.Id] = ops };

                Assert.True(DokanUsbDriveProvider.IsMountedOrStopping(vault.Id));
                Assert.Null(VaultFilesInUse.FindInVault(vault));

                // Attribute-only probe handle must NOT trigger FindFileInUse.
                var attrInfo = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs\\report.pdf", DokanFileAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, attrInfo));
                Assert.Null(VaultFilesInUse.FindInVault(vault));
                ops.Cleanup("\\docs\\report.pdf", attrInfo);
                ops.CloseFile("\\docs\\report.pdf", attrInfo);

                // ReadData handle triggers FindFileInUse, VaultFilesInUse.FindInVault, and FindInVaultTarget (file & ancestor dir).
                var readInfo = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\docs\\report.pdf", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));

                var inVault = VaultFilesInUse.FindInVault(vault);
                Assert.NotNull(inVault);
                Assert.Equal(@"Z:\docs\report.pdf", inVault!.Value.FilePath);
                Assert.Equal("report.pdf", inVault.Value.FileName);
                Assert.Null(inVault.Value.AppName);

                var byDir = VaultFilesInUse.FindInVaultTarget(vault, "docs");
                Assert.NotNull(byDir);
                Assert.Equal(@"Z:\docs\report.pdf", byDir!.Value.FilePath);

                var byFile = VaultFilesInUse.FindInVaultTarget(vault, "docs/report.pdf");
                Assert.NotNull(byFile);
                Assert.Equal("report.pdf", byFile!.Value.FileName);

                Assert.Null(VaultFilesInUse.FindInVaultTarget(vault, "other"));

                ops.Cleanup("\\docs\\report.pdf", readInfo);
                ops.CloseFile("\\docs\\report.pdf", readInfo);
                Assert.Null(VaultFilesInUse.FindInVault(vault));

                // VaultExplorerWindow.RealPath and ResolveTypedPath resolve Z:\ and Z:\docs\sub.
                Assert.Equal(@"Z:\", VaultExplorerWindow.RealPath(vault, ""));
                Assert.Equal(@"Z:\docs\report.pdf", VaultExplorerWindow.RealPath(vault, "docs/report.pdf"));

                var rootLoc = VaultExplorerWindow.ResolveTypedPath([vault], @"Z:\", "other-vault");
                Assert.Equal(new ExplorerLocation(vault.Id, ""), rootLoc);

                var subLoc = VaultExplorerWindow.ResolveTypedPath([vault], @"Z:\docs\sub", "other-vault");
                Assert.Equal(new ExplorerLocation(vault.Id, "docs/sub"), subLoc);

                // Unmounted USB vault falls back to vault.Name (not stale SyncFolder) and IsMountedOrStopping is false.
                DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>();
                Assert.False(DokanUsbDriveProvider.IsMountedOrStopping(vault.Id));
                var vaultWithStaleSync = vault with { SyncFolder = @"C:\Stale\Sync" };
                Assert.Equal("UsbVault", VaultExplorerWindow.RealPath(vaultWithStaleSync, ""));
                Assert.Equal(@"UsbVault\docs\report.pdf", VaultExplorerWindow.RealPath(vaultWithStaleSync, "docs/report.pdf"));
            }
            finally
            {
                VaultCatalog.ExperimentalFeaturesForTesting.Value = prevExp;
                DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
                DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
                DokanUsbDriveProvider.OperationsForTesting.Value = prevOps;
            }
        }
    }

    private sealed class ObservingTimestampBackend(IVaultBackend inner, bool ignorePutModifiedUtc) : IVaultBackend
    {
        public int OpenReadCalls;
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenReadCalls);
            return inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        }
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref OpenReadCalls);
            return inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        }
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
            ignorePutModifiedUtc
                ? inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken)
                : inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) =>
            inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task MultiHandle_timestamp_sync_preserves_ContractB_ContractC_attribute_handles_and_delegated_T2()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new ObservingTimestampBackend(inner, ignorePutModifiedUtc: true);
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("rev1-original-content")))
                await backend.PutFileAsync("doc.txt", seed);
            using (var seedAttr = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
                await backend.PutFileAsync("attr-sync.txt", seedAttr);
            using (var seedTs = new MemoryStream(Encoding.UTF8.GetBytes("seed")))
                await backend.PutFileAsync("ts-delegate.txt", seedTs);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MultiHandleTs", cts.Token);

            // 1. Stale data handle B opened at r1 must NOT be bumped to r2 when A commits r2 and runs SetFileTime;
            //    and active Contract-C read handle C on r2 must NOT have its read handle disposed when A runs SetFileTime.
            var handleB = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\doc.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleB));

            var handleA = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\doc.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleA));
            var rev2Bytes = Encoding.UTF8.GetBytes("rev2-updated-by-A-longer");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\doc.txt", rev2Bytes, out _, 0, handleA));
            ops.Cleanup("\\doc.txt", handleA);
            ops.CloseFile("\\doc.txt", handleA);

            // Open reader C on r2 and read first 4 bytes so C holds an active Contract-C read handle.
            var handleC = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\doc.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleC));
            var head = new byte[4];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\doc.txt", head, out var headRead, 0, handleC));
            Assert.Equal(4, headRead);
            Assert.Equal("rev2", Encoding.UTF8.GetString(head));
            var opensBeforeSetTime = Volatile.Read(ref backend.OpenReadCalls);

            // Another handle A2 on r2 runs ApplyPendingTimestampAsync on r2 while stale B (r1) and active reader C (r2) are open.
            var handleA2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\doc.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleA2));
            var tsA = new DateTime(2024, 7, 8, 9, 10, 11, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\doc.txt", null, null, tsA, handleA2));

            // Active reader C must keep using its already-open read handle (no extra OpenReadAsync) and read the remainder cleanly.
            var rest = new byte[rev2Bytes.Length - 4];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\doc.txt", rest, out var restRead, 4, handleC));
            Assert.Equal(rest.Length, restRead);
            Assert.Equal(Encoding.UTF8.GetString(rev2Bytes[4..]), Encoding.UTF8.GetString(rest));
            Assert.Equal(opensBeforeSetTime, Volatile.Read(ref backend.OpenReadCalls));

            // Stale handle B (still bound to r1) must fail Contract-B/C checks rather than silently advancing to r2.
            var staleReadBuf = new byte[8];
            Assert.Equal(DokanResult.SharingViolation, ops.ReadFile("\\doc.txt", staleReadBuf, out _, 0, handleB));
            Assert.Equal(DokanResult.SharingViolation, ops.SetFileTime("\\doc.txt", null, null, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), handleB));

            ops.Cleanup("\\doc.txt", handleC);
            ops.CloseFile("\\doc.txt", handleC);
            ops.Cleanup("\\doc.txt", handleB);
            ops.CloseFile("\\doc.txt", handleB);
            ops.Cleanup("\\doc.txt", handleA2);
            ops.CloseFile("\\doc.txt", handleA2);

            // 2. Attribute-only handle H2 opened at r1 CAN SetFileTime after H1 commits r2 without false SharingViolation.
            var attrH2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\attr-sync.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, attrH2));

            var writerH1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\attr-sync.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, writerH1));
            var v2Bytes = Encoding.UTF8.GetBytes("v2-updated");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\attr-sync.txt", v2Bytes, out _, 0, writerH1));
            ops.Cleanup("\\attr-sync.txt", writerH1);
            ops.CloseFile("\\attr-sync.txt", writerH1);

            var attrTargetUtc = new DateTime(2024, 9, 10, 11, 12, 13, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\attr-sync.txt", null, null, attrTargetUtc, attrH2));
            ops.Cleanup("\\attr-sync.txt", attrH2);
            ops.CloseFile("\\attr-sync.txt", attrH2);

            var attrEntry = await backend.CurrentFileAsync("attr-sync.txt");
            Assert.NotNull(attrEntry);
            Assert.True(Math.Abs((attrEntry!.ModifiedUtc.UtcDateTime - attrTargetUtc).TotalSeconds) < 2.0);

            // 3. H1.SetFileTime(T1) followed by delegated H2.SetFileTime(T2) commits T2 rather than reverting to T1.
            var delH1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-delegate.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, delH1));
            var delPayload = Encoding.UTF8.GetBytes("payload-from-h1");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ts-delegate.txt", delPayload, out _, 0, delH1));

            var t1 = new DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var t2 = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\ts-delegate.txt", null, null, t1, delH1));

            var delH2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-delegate.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, delH2));
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\ts-delegate.txt", null, null, t2, delH2));
            ops.Cleanup("\\ts-delegate.txt", delH2);
            ops.CloseFile("\\ts-delegate.txt", delH2);

            ops.Cleanup("\\ts-delegate.txt", delH1);
            ops.CloseFile("\\ts-delegate.txt", delH1);

            var delEntry = await backend.CurrentFileAsync("ts-delegate.txt");
            Assert.NotNull(delEntry);
            Assert.True(Math.Abs((delEntry!.ModifiedUtc.UtcDateTime - t2).TotalSeconds) < 2.0,
                $"Expected delegated timestamp {t2:O}, got {delEntry.ModifiedUtc.UtcDateTime:O}");
        }
    }

    [Fact]
    public async Task SetAllocationSize_shrink_on_empty_file_clears_preallocatedHint_and_releases_activeWrites()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var empty = new MemoryStream())
                await backend.PutFileAsync("empty-alloc.bin", empty);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "AllocShrinkClear", cts.Token);

            var tail = Encoding.UTF8.GetBytes("TAIL");
            var head = Encoding.UTF8.GetBytes("HEAD");

            // 1. Existing empty file: SetAllocationSize(64 MiB) -> SetAllocationSize(0) clears _preallocatedHint and releases _activeWrites.
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\empty-alloc.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\empty-alloc.bin", 64L * 1024 * 1024, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\empty-alloc.bin", 0, info));

            // Because _activeWrites was released, another handle can claim SetEndOfFile(0) cleanly (not SharingViolation).
            var peer = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\empty-alloc.bin", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, peer));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\empty-alloc.bin", 0, peer));
            ops.Cleanup("\\empty-alloc.bin", peer);
            ops.CloseFile("\\empty-alloc.bin", peer);

            // Subsequent < 16 MiB seek-back writes succeed in RAM (did NOT trigger > 16 MiB Pipe streaming).
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\empty-alloc.bin", tail, out var nTail, 4096, info));
            Assert.Equal(tail.Length, nTail);
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\empty-alloc.bin", head, out var nHead, 0, info));
            Assert.Equal(head.Length, nHead);
            ops.Cleanup("\\empty-alloc.bin", info);
            ops.CloseFile("\\empty-alloc.bin", info);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("empty-alloc.bin", ms);
                var data = ms.ToArray();
                Assert.Equal(4096 + tail.Length, data.Length);
                Assert.Equal(head, data[..head.Length]);
                Assert.Equal(tail, data[4096..(4096 + tail.Length)]);
            }

            // 2. New empty file: SetAllocationSize(64 MiB) -> SetAllocationSize(8192) also clears _preallocatedHint so seek-back RAM writes succeed.
            var smallInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\empty-alloc-8k.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, smallInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\empty-alloc-8k.bin", 64L * 1024 * 1024, smallInfo));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\empty-alloc-8k.bin", 8192, smallInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\empty-alloc-8k.bin", tail, out _, 4096, smallInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\empty-alloc-8k.bin", head, out _, 0, smallInfo));
            ops.Cleanup("\\empty-alloc-8k.bin", smallInfo);
            ops.CloseFile("\\empty-alloc-8k.bin", smallInfo);

            using (var ms = new MemoryStream())
            {
                await backend.ReadFileAsync("empty-alloc-8k.bin", ms);
                var data = ms.ToArray();
                Assert.Equal(4096 + tail.Length, data.Length);
                Assert.Equal(head, data[..head.Length]);
                Assert.Equal(tail, data[4096..(4096 + tail.Length)]);
            }
        }
    }

    [Fact]
    public async Task Uncommitted_MoveFile_replace_then_DeletePending_deletes_replaced_target()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("original-target")))
                await backend.PutFileAsync("target.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveReplaceDelete", cts.Token);

            var tempInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\temp.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, tempInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\temp.tmp", Encoding.UTF8.GetBytes("uncommitted-temp"), out _, 0, tempInfo));

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\temp.tmp", "\\target.txt", replace: true, tempInfo));
            Assert.Equal(DokanResult.Success, ops.DeleteFile("\\target.txt", tempInfo));
            tempInfo.DeletePending = true;

            ops.Cleanup("\\target.txt", tempInfo);
            ops.CloseFile("\\target.txt", tempInfo);

            Assert.Null(await backend.CurrentFileAsync("target.txt"));
            Assert.Null(await backend.CurrentFileAsync("temp.tmp"));
        }
    }

    [Fact]
    public async Task ServerSide_MoveFile_updates_other_open_handles_VaultPath_for_FindFileInUse_and_lazy_ReadFile()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var payloadA = Encoding.UTF8.GetBytes("shared-reader-rename-payload");
            using (var ms = new MemoryStream(payloadA))
                await backend.PutFileAsync("a.txt", ms);
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("old-destination-c")))
                await backend.PutFileAsync("c.txt", ms);

            const string vaultId = "v-move-open-handles";
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveOpenHandles", cts.Token, vaultId: vaultId);

            var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
            var prevOps = DokanUsbDriveProvider.OperationsForTesting.Value;
            try
            {
                DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vaultId] = 'Z' };
                DokanUsbDriveProvider.OperationsForTesting.Value = new Dictionary<string, VaultDokanOperations> { [vaultId] = ops };

                // Open shared reader H1 on \a.txt without reading yet (lazy read handle).
                var h1 = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.ReadData, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1));
                Assert.NotNull(DokanUsbDriveProvider.FindFileInUse(vaultId, "a.txt"));
                Assert.Null(DokanUsbDriveProvider.FindFileInUse(vaultId, "b.txt"));

                // H2 renames \a.txt -> \b.txt while H1 stays open.
                var h2 = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));
                Assert.Equal(DokanResult.Success, ops.MoveFile("\\a.txt", "\\b.txt", replace: false, h2));
                ops.Cleanup("\\b.txt", h2);
                ops.CloseFile("\\b.txt", h2);

                // H1's VaultPath must now be "b.txt": FindFileInUse("b.txt") detects H1 and lazy ReadFile succeeds.
                Assert.Null(DokanUsbDriveProvider.FindFileInUse(vaultId, "a.txt"));
                var inUseB = DokanUsbDriveProvider.FindFileInUse(vaultId, "b.txt");
                Assert.NotNull(inUseB);
                Assert.Equal(@"Z:\b.txt", inUseB!.Value.FilePath);
                Assert.Equal("b.txt", inUseB.Value.FileName);

                var readBuf = new byte[payloadA.Length];
                Assert.Equal(DokanResult.Success, ops.ReadFile("\\b.txt", readBuf, out var nRead, 0, h1));
                Assert.Equal(payloadA.Length, nRead);
                Assert.Equal(payloadA, readBuf);
                ops.Cleanup("\\b.txt", h1);
                ops.CloseFile("\\b.txt", h1);

                // Replace \c.txt with \b.txt while H1b is open on \b.txt and H3 is open on old \c.txt.
                var h1b = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\b.txt", DokanFileAccess.ReadData, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1b));
                var h3 = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\c.txt", DokanFileAccess.ReadData, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h3));

                var h4 = new FakeFileInfo();
                Assert.Equal(DokanResult.Success, ops.CreateFile("\\b.txt", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h4));
                Assert.Equal(DokanResult.Success, ops.MoveFile("\\b.txt", "\\c.txt", replace: true, h4));
                ops.Cleanup("\\c.txt", h4);
                ops.CloseFile("\\c.txt", h4);

                // H1b updated to "c.txt" and reads payloadA cleanly; H3 (opened on old c.txt) is NOT bumped to b.txt's revision.
                Assert.Null(DokanUsbDriveProvider.FindFileInUse(vaultId, "b.txt"));
                Assert.NotNull(DokanUsbDriveProvider.FindFileInUse(vaultId, "c.txt"));
                var readAgain = new byte[payloadA.Length];
                Assert.Equal(DokanResult.Success, ops.ReadFile("\\c.txt", readAgain, out var nReadAgain, 0, h1b));
                Assert.Equal(payloadA.Length, nReadAgain);
                Assert.Equal(payloadA, readAgain);

                var staleC = new byte[8];
                Assert.Equal(DokanResult.SharingViolation, ops.ReadFile("\\c.txt", staleC, out _, 0, h3));

                ops.Cleanup("\\c.txt", h3);
                ops.CloseFile("\\c.txt", h3);
                ops.Cleanup("\\c.txt", h1b);
                ops.CloseFile("\\c.txt", h1b);
            }
            finally
            {
                DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
                DokanUsbDriveProvider.OperationsForTesting.Value = prevOps;
            }
        }
    }

    private sealed class DelayedMoveBackend(IVaultBackend inner) : IVaultBackend
    {
        public TaskCompletionSource MoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public async Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
        {
            MoveStarted.TrySetResult();
            await ReleaseMove.Task.WaitAsync(cancellationToken);
            return await inner.MoveAsync(oldPath, newPath, cancellationToken);
        }
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Flushed_activeWrite_resets_explicit_timestamp_preserves_revision_and_rolls_back_failed_SetFileTime()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "TimestampConvergence", cts.Token);

            // 1. H1 flushes with explicit T1 -> H2 sets T2 while H1 is clean in _activeWrites -> H1 writes & flushes again
            //    and must NOT revert to T1 (and must not hit StorageConflictException).
            var t1 = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var t2 = new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc);

            var h1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-reopen.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, h1));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ts-reopen.txt", Encoding.UTF8.GetBytes("v1"), out _, 0, h1));
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\ts-reopen.txt", null, null, t1, h1));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ts-reopen.txt", h1));

            var afterT1 = await backend.CurrentFileAsync("ts-reopen.txt");
            Assert.NotNull(afterT1);
            Assert.True(Math.Abs((afterT1!.ModifiedUtc.UtcDateTime - t1).TotalSeconds) < 2.0);

            var h2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-reopen.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\ts-reopen.txt", null, null, t2, h2));
            ops.Cleanup("\\ts-reopen.txt", h2);
            ops.CloseFile("\\ts-reopen.txt", h2);

            var afterT2 = await backend.CurrentFileAsync("ts-reopen.txt");
            Assert.NotNull(afterT2);
            Assert.True(Math.Abs((afterT2!.ModifiedUtc.UtcDateTime - t2).TotalSeconds) < 2.0);

            var beforeSecondWrite = DateTime.UtcNow.AddSeconds(-5);
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ts-reopen.txt", Encoding.UTF8.GetBytes("v2-newer-write"), out _, 0, h1));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ts-reopen.txt", h1));
            ops.Cleanup("\\ts-reopen.txt", h1);
            ops.CloseFile("\\ts-reopen.txt", h1);

            var afterSecond = await backend.CurrentFileAsync("ts-reopen.txt");
            Assert.NotNull(afterSecond);
            Assert.True(afterSecond!.ModifiedUtc.UtcDateTime >= beforeSecondWrite,
                $"Expected second write to advance ModifiedUtc to ~UtcNow (>= {beforeSecondWrite:O}), not stick on T1; got {afterSecond.ModifiedUtc.UtcDateTime:O}");

            // 2. H2 opened while H1 is clean in _activeWrites preserves Revision; after remote update, H2.SetFileTime fails with
            //    SharingViolation and clears PendingTimestampSyncUtc so H2.Cleanup never overwrites remote timestamp.
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("seed-rev1")))
                await backend.PutFileAsync("ts-rev.txt", seed);
            ops.InvalidateAllDirectories();

            var writer = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-rev.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, writer));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ts-rev.txt", Encoding.UTF8.GetBytes("writer-rev2"), out _, 0, writer));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ts-rev.txt", writer));

            var attrWhileActive = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ts-rev.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, attrWhileActive));
            ops.Cleanup("\\ts-rev.txt", writer);
            ops.CloseFile("\\ts-rev.txt", writer);

            var remoteUtc = new DateTime(2025, 11, 12, 13, 14, 15, DateTimeKind.Utc);
            using (var remoteMs = new MemoryStream(Encoding.UTF8.GetBytes("remote-rev3-longer")))
                await backend.PutFileAsync("ts-rev.txt", remoteMs);
            await backend.SetModifiedTimeAsync("ts-rev.txt", remoteUtc);

            var staleUtc = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            Assert.Equal(DokanResult.SharingViolation, ops.SetFileTime("\\ts-rev.txt", null, null, staleUtc, attrWhileActive));
            ops.Cleanup("\\ts-rev.txt", attrWhileActive);
            ops.CloseFile("\\ts-rev.txt", attrWhileActive);

            var finalEntry = await backend.CurrentFileAsync("ts-rev.txt");
            Assert.NotNull(finalEntry);
            Assert.True(Math.Abs((finalEntry!.ModifiedUtc.UtcDateTime - remoteUtc).TotalSeconds) < 2.0,
                $"Expected remote timestamp {remoteUtc:O} to survive failed SetFileTime + Cleanup, got {finalEntry.ModifiedUtc.UtcDateTime:O}");
        }
    }

    [Fact]
    public async Task Uncommitted_MoveFile_replace_commits_target_so_subsequent_MoveFile_does_not_resurrect_old_target()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("old-B-must-not-resurrect")))
                await backend.PutFileAsync("b.txt", seed);
            using (var seedConflict = new MemoryStream(Encoding.UTF8.GetBytes("conflict-r1")))
                await backend.PutFileAsync("conflict-b.txt", seedConflict);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveReplaceCommit", cts.Token);

            // 1. Uncommitted A -> MoveFile(A, B, replace: true) commits B immediately -> MoveFile(B, C, replace: false)
            //    moves B to C on the server so old B is gone and C has A's data.
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            var payload = Encoding.UTF8.GetBytes("new-content-from-A");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\a.txt", payload, out _, 0, info));

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\a.txt", "\\b.txt", replace: true, info));
            using (var checkB = new MemoryStream())
            {
                await backend.ReadFileAsync("b.txt", checkB);
                Assert.Equal(payload, checkB.ToArray());
            }

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\b.txt", "\\c.txt", replace: false, info));
            ops.Cleanup("\\c.txt", info);
            ops.CloseFile("\\c.txt", info);

            Assert.Null(await backend.CurrentFileAsync("a.txt"));
            Assert.Null(await backend.CurrentFileAsync("b.txt"));
            using (var checkC = new MemoryStream())
            {
                await backend.ReadFileAsync("c.txt", checkC);
                Assert.Equal(payload, checkC.ToArray());
            }

            // 2. If uncommitted MoveFile(replace: true) fails due to remote conflict on target, path & expectedEntry revert cleanly.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, rootInfo));
            ops.Cleanup("\\", rootInfo);
            ops.CloseFile("\\", rootInfo);

            using (var remoteMs = new MemoryStream(Encoding.UTF8.GetBytes("conflict-r2-remote")))
                await backend.PutFileAsync("conflict-b.txt", remoteMs);

            var draft = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft-a.txt", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, draft));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft-a.txt", Encoding.UTF8.GetBytes("draft-payload"), out _, 0, draft));
            Assert.Equal(DokanResult.SharingViolation, ops.MoveFile("\\draft-a.txt", "\\conflict-b.txt", replace: true, draft));
            ops.Cleanup("\\draft-a.txt", draft);
            ops.CloseFile("\\draft-a.txt", draft);

            using (var checkConflict = new MemoryStream())
            {
                await backend.ReadFileAsync("conflict-b.txt", checkConflict);
                Assert.Equal("conflict-r2-remote", Encoding.UTF8.GetString(checkConflict.ToArray()));
            }
            using (var checkDraft = new MemoryStream())
            {
                await backend.ReadFileAsync("draft-a.txt", checkDraft);
                Assert.Equal("draft-payload", Encoding.UTF8.GetString(checkDraft.ToArray()));
            }
        }
    }

    [Fact]
    public async Task Concurrent_WriteFile_during_MoveFile_rekeys_activeWrites_and_cleanedUp_child_allows_dir_MoveFile()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new DelayedMoveBackend(inner);
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("initial-payload")))
                await inner.PutFileAsync("a.txt", seed);
            await inner.AddDirectoryAsync("folder");
            var childBytes = Encoding.UTF8.GetBytes("child-paging-data");
            using (var seedChild = new MemoryStream(childBytes))
                await inner.PutFileAsync("folder/child.txt", seedChild);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ConcurrentMoveRekey", cts.Token);

            // 1. Concurrent WriteFile on H1 while H2 is mid-flight in MoveFile("a.txt", "b.txt") is rejected with SharingViolation
            //    by the in-flight move reservation; once MoveFile finishes, H1's path is updated to "b.txt", WriteFile succeeds,
            //    and H1 Cleanup commits to "b.txt" leaving zero zombie "a.txt" entry.
            var h1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1));
            var h2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));

            var moveTask = Task.Run(() => ops.MoveFile("\\a.txt", "\\b.txt", replace: false, h2));
            await backend.MoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var edited = Encoding.UTF8.GetBytes("edited-while-moving!");
            Assert.Equal(DokanResult.SharingViolation, ops.WriteFile("\\a.txt", edited, out var blockedWritten, 0, h1));
            Assert.Equal(0, blockedWritten);

            backend.ReleaseMove.TrySetResult();
            Assert.Equal(DokanResult.Success, await moveTask.WaitAsync(TimeSpan.FromSeconds(5)));
            ops.Cleanup("\\b.txt", h2);
            ops.CloseFile("\\b.txt", h2);

            Assert.Equal(DokanResult.Success, ops.WriteFile("\\a.txt", edited, out var written, 0, h1));
            Assert.Equal(edited.Length, written);

            ops.Cleanup("\\b.txt", h1);
            ops.CloseFile("\\b.txt", h1);

            Assert.False(ops.HasActiveWrites);
            using (var checkB = new MemoryStream())
            {
                await inner.ReadFileAsync("b.txt", checkB);
                Assert.Equal(edited, checkB.ToArray());
            }

            // Creating a brand-new \a.txt must succeed (proving no zombie "a.txt" entry remains in _activeWrites).
            var recreateA = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, recreateA));
            ops.Cleanup("\\a.txt", recreateA);
            ops.CloseFile("\\a.txt", recreateA);

            // 2. Cleaned-up child handle (IsCleanedUp == true, CloseFile not yet called) must NOT block directory MoveFile,
            //    and its VaultPath updates so a delayed paging read still hits the renamed path.
            var childInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\folder\\child.txt", DokanFileAccess.ReadData, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, childInfo));
            ops.Cleanup("\\folder\\child.txt", childInfo);

            var dirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\folder", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\folder", "\\folder-renamed", replace: false, dirInfo));
            ops.Cleanup("\\folder-renamed", dirInfo);
            ops.CloseFile("\\folder-renamed", dirInfo);

            var pagingBuf = new byte[childBytes.Length];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\folder\\child.txt", pagingBuf, out var pagingRead, 0, childInfo));
            Assert.Equal(childBytes.Length, pagingRead);
            Assert.Equal(childBytes, pagingBuf);
            ops.CloseFile("\\folder\\child.txt", childInfo);
        }
    }

    [Fact]
    public async Task ContractC_GetFileInformation_streaming_failure_poison_and_expired_dirCache_parent_check()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var initialBytes = Encoding.UTF8.GetBytes("12345");
            using (var seed = new MemoryStream(initialBytes))
                await backend.PutFileAsync("contract-c.txt", seed);
            await backend.AddDirectoryAsync("sub");
            await backend.AddDirectoryAsync("sub/nested");

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ContractCAndTtl", cts.Token) { CacheTtlMs = 25 };

            // 1. Open read handle GetFileInformation preserves Contract-C size & existence even after remote overwrite/delete.
            var readInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\contract-c.txt", DokanFileAccess.ReadData, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));

            using (var remoteMs = new MemoryStream(Encoding.UTF8.GetBytes("1234567890-much-longer")))
                await backend.PutFileAsync("contract-c.txt", remoteMs);
            ops.InvalidateAllDirectories();

            Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\contract-c.txt", out var fiAfterUpdate, readInfo));
            Assert.Equal(initialBytes.Length, fiAfterUpdate.Length);

            await backend.DeleteAsync("contract-c.txt");
            ops.InvalidateAllDirectories();

            Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\contract-c.txt", out var fiAfterDelete, readInfo));
            Assert.Equal(initialBytes.Length, fiAfterDelete.Length);
            ops.Cleanup("\\contract-c.txt", readInfo);
            ops.CloseFile("\\contract-c.txt", readInfo);

            // 2. Expired _dirCache of a remotely-deleted folder rejects CreateNew("\\sub\\new.txt") with PathNotFound.
            var subInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\sub", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, subInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\sub", out _, subInfo));
            ops.Cleanup("\\sub", subInfo);
            ops.CloseFile("\\sub", subInfo);

            var nestedInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\sub\\nested", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, nestedInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\sub\\nested", out _, nestedInfo));
            ops.Cleanup("\\sub\\nested", nestedInfo);
            ops.CloseFile("\\sub\\nested", nestedInfo);

            await backend.DeleteAsync("sub/nested");
            await backend.DeleteAsync("sub");
            await Task.Delay(50);

            var newChild = new FakeFileInfo();
            Assert.Equal(DokanResult.PathNotFound, ops.CreateFile("\\sub\\new.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, newChild));
            Assert.Null(await backend.CurrentFileAsync("sub"));

            // 3. InvalidateSubtree immediately clears nested child cache even before TTL expires.
            ops.CacheTtlMs = 60_000;
            await backend.AddDirectoryAsync("parent");
            await backend.AddDirectoryAsync("parent/child");
            ops.InvalidateAllDirectories();
            var parentChildInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\parent\\child", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, parentChildInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\parent\\child", out _, parentChildInfo));
            ops.Cleanup("\\parent\\child", parentChildInfo);
            ops.CloseFile("\\parent\\child", parentChildInfo);

            await backend.DeleteAsync("parent/child");
            await backend.DeleteAsync("parent");
            ops.InvalidateSubtree("");

            var afterSubtreeInv = new FakeFileInfo();
            Assert.Equal(DokanResult.PathNotFound, ops.CreateFile("\\parent\\child\\file.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, afterSubtreeInv));
        }

        // 4. Streaming pipe upload failure immediately poisons the session and clears HasActiveWrites before Cleanup.
        var (innerFail, _) = CreateTestBackend();
        var failingBackend = new FailingStreamUploadBackend(innerFail, failAfterBytes: 128 * 1024);
        await using (failingBackend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(failingBackend, "StreamPoisonTest", cts.Token);

            var streamInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\poison-stream.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, streamInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\poison-stream.bin", 20L * 1024 * 1024, streamInfo));
            Assert.True(ops.HasActiveWrites);

            var chunk = new byte[1024 * 1024];
            NtStatus lastStatus = DokanResult.Success;
            for (var i = 0; i < 20; i++)
            {
                lastStatus = ops.WriteFile("\\poison-stream.bin", chunk, out _, (long)i * chunk.Length, streamInfo);
                if (lastStatus != DokanResult.Success) break;
            }
            Assert.NotEqual(DokanResult.Success, lastStatus);
            Assert.False(ops.HasActiveWrites);
            Assert.Equal(DokanResult.NotImplemented, ops.FlushFileBuffers("\\poison-stream.bin", streamInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\poison-stream.bin", chunk, out _, 0, streamInfo));

            ops.Cleanup("\\poison-stream.bin", streamInfo);
            ops.CloseFile("\\poison-stream.bin", streamInfo);
        }
    }

    private sealed class DelayedFailingPutBackend(IVaultBackend inner, string failTargetPath) : IVaultBackend
    {
        public TaskCompletionSource PutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
            PutVersionAsync(vaultPath, plaintext, expected, null, cancellationToken);
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            if (string.Equals(vaultPath, failTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                PutStarted.TrySetResult();
                await ReleasePut.Task.WaitAsync(cancellationToken);
                throw new StorageConflictException(vaultPath, "simulated conflict during MoveFile replace");
            }
            await inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
        }
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task MoveFile_replace_dual_path_reservation_presized_guard_and_faulted_activeWrites_isolation()
    {
        // 1. Concurrent CreateNew(oldPath) during in-flight failing MoveFile(oldPath -> newPath, replace: true) returns SharingViolation
        //    and FindFiles does not emit duplicate entries while both paths are reserved.
        var (inner, _) = CreateTestBackend();
        var backend = new DelayedFailingPutBackend(inner, "target.txt");
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("existing-target-content")))
                await inner.PutFileAsync("target.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "DualReserveTest", cts.Token);

            var draft = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draft.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, draft));
            var draftPayload = Encoding.UTF8.GetBytes("draft-content");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draft.tmp", draftPayload, out _, 0, draft));

            var moveTask = Task.Run(() => ops.MoveFile("\\draft.tmp", "\\target.txt", replace: true, draft));
            await backend.PutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrent CreateNew on oldPath MUST be rejected with SharingViolation while MoveFile commit is in flight.
            var thief = new FakeFileInfo();
            Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\draft.tmp", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, thief));

            // FindFiles during dual-key reservation must NOT list stale oldPath alongside newPath.
            var rootInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootInfo));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var midEntries, rootInfo));
            Assert.DoesNotContain(midEntries, e => e.FileName.Equals("draft.tmp", StringComparison.OrdinalIgnoreCase));
            Assert.Single(midEntries, e => e.FileName.Equals("target.txt", StringComparison.OrdinalIgnoreCase));
            ops.Cleanup("\\", rootInfo);
            ops.CloseFile("\\", rootInfo);

            // FindFileInUse reports both in-flight move endpoints as in-use so VaultFilesInUse protects them until the move finishes.
            Assert.NotNull(ops.FindFileInUse('Z', "draft.tmp"));
            Assert.NotNull(ops.FindFileInUse('Z', "target.txt"));

            // Release the failing PutVersionAsync -> MoveFile returns SharingViolation and reverts draft cleanly back to draft.tmp.
            backend.ReleasePut.TrySetResult();
            Assert.Equal(DokanResult.SharingViolation, await moveTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // After rollback, draft commits cleanly to draft.tmp and target.txt stays untouched.
            ops.Cleanup("\\draft.tmp", draft);
            ops.CloseFile("\\draft.tmp", draft);
            Assert.False(ops.HasActiveWrites);

            using (var checkDraft = new MemoryStream())
            {
                await inner.ReadFileAsync("draft.tmp", checkDraft);
                Assert.Equal(draftPayload, checkDraft.ToArray());
            }
            using (var checkTarget = new MemoryStream())
            {
                await inner.ReadFileAsync("target.txt", checkTarget);
                Assert.Equal("existing-target-content", Encoding.UTF8.GetString(checkTarget.ToArray()));
            }

            // 2. Pre-sized unwritten > 16 MiB MoveFile(replace: true) returns NotImplemented cleanly without poisoning or leaving a ghost file.
            var preSized = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\presized.tmp", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, preSized));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\presized.tmp", 20L * 1024 * 1024, preSized));
            Assert.Equal(DokanResult.NotImplemented, ops.MoveFile("\\presized.tmp", "\\target.txt", replace: true, preSized));

            // Target is untouched, and abandoning pre-sized handle leaves no ghost file in vault or _activeWrites.
            preSized.DeletePending = true;
            ops.Cleanup("\\presized.tmp", preSized);
            ops.CloseFile("\\presized.tmp", preSized);
            Assert.False(ops.HasActiveWrites);
            Assert.Null(await inner.CurrentFileAsync("presized.tmp"));
            using (var checkTarget2 = new MemoryStream())
            {
                await inner.ReadFileAsync("target.txt", checkTarget2);
                Assert.Equal("existing-target-content", Encoding.UTF8.GetString(checkTarget2.ToArray()));
            }
        }

        // 3. Faulted session calling WriteFile / SetEndOfFile / SetAllocationSize returns NotImplemented BEFORE TryClaimActiveWrite
        //    and never re-inserts into _activeWrites or appears in FindFiles / FindFileInUse.
        var (innerFail, _) = CreateTestBackend();
        var failingBackend = new FailingStreamUploadBackend(innerFail, failAfterBytes: 128 * 1024);
        await using (failingBackend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(failingBackend, "FaultedGuardTest", cts.Token);

            var faultInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\faulted.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, faultInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\faulted.bin", 20L * 1024 * 1024, faultInfo));

            var chunk = new byte[1024 * 1024];
            NtStatus lastStatus = DokanResult.Success;
            for (var i = 0; i < 20; i++)
            {
                lastStatus = ops.WriteFile("\\faulted.bin", chunk, out _, (long)i * chunk.Length, faultInfo);
                if (lastStatus != DokanResult.Success) break;
            }
            Assert.NotEqual(DokanResult.Success, lastStatus);

            // Subsequent mutating calls on the faulted session must return NotImplemented without re-claiming _activeWrites.
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\faulted.bin", chunk, out _, 0, faultInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.SetEndOfFile("\\faulted.bin", 1024, faultInfo));
            Assert.Equal(DokanResult.NotImplemented, ops.SetAllocationSize("\\faulted.bin", 1024, faultInfo));
            Assert.False(ops.HasActiveWrites);

            var rootCheck = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Directory, rootCheck));
            Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var afterFaultEntries, rootCheck));
            Assert.DoesNotContain(afterFaultEntries, e => e.FileName.Equals("faulted.bin", StringComparison.OrdinalIgnoreCase));
            ops.Cleanup("\\", rootCheck);
            ops.CloseFile("\\", rootCheck);

            ops.Cleanup("\\faulted.bin", faultInfo);
            ops.CloseFile("\\faulted.bin", faultInfo);
        }
    }

    [Fact]
    public async Task SameHandle_MoveFile_after_remote_Rev2_update_preserves_ContractB_and_ContractC()
    {
        await using var backend = new CaseSensitiveMemoryVaultBackend();
        {
            using (var seedRead = new MemoryStream(Encoding.UTF8.GetBytes("read-rev1-initial")))
                await backend.PutFileAsync("read-a.txt", seedRead);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveRevBinding", cts.Token);

            // 1. Contract B: H1 writes & flushes Rev1 -> remote updates a.txt to Rev2 -> H1 calls MoveFile("a.txt", "b.txt")
            //    -> H1's subsequent WriteFile + FlushFileBuffers must fail with SharingViolation and never clobber Rev2.
            var h1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, h1));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\a.txt", Encoding.UTF8.GetBytes("rev1-local"), out _, 0, h1));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\a.txt", h1));

            var rev2Bytes = Encoding.UTF8.GetBytes("rev2-remote-must-survive");
            using (var remoteMs = new MemoryStream(rev2Bytes))
                await backend.PutFileAsync("a.txt", remoteMs);
            ops.InvalidateAllDirectories();

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\a.txt", "\\b.txt", replace: false, h1));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\b.txt", Encoding.UTF8.GetBytes("stale-rev1-clobber"), out _, 0, h1));
            Assert.Equal(DokanResult.SharingViolation, ops.FlushFileBuffers("\\b.txt", h1));
            ops.Cleanup("\\b.txt", h1);
            ops.CloseFile("\\b.txt", h1);

            using (var checkB = new MemoryStream())
            {
                await backend.ReadFileAsync("b.txt", checkB);
                Assert.Equal(rev2Bytes, checkB.ToArray());
            }

            // 2. Contract C: H2 opens read-a.txt at Rev1 -> remote updates read-a.txt to Rev2 -> H2 calls MoveFile("read-a.txt", "read-b.txt")
            //    -> H2's subsequent ReadFile must fail with SharingViolation instead of silently reading Rev2.
            var h2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\read-a.txt", DokanFileAccess.ReadData | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));

            var remoteReadRev2 = Encoding.UTF8.GetBytes("read-rev2-remote-different-length");
            using (var remoteReadMs = new MemoryStream(remoteReadRev2))
                await backend.PutFileAsync("read-a.txt", remoteReadMs);
            ops.InvalidateAllDirectories();

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\read-a.txt", "\\read-b.txt", replace: false, h2));
            var buf = new byte[16];
            Assert.Equal(DokanResult.SharingViolation, ops.ReadFile("\\read-b.txt", buf, out var bytesRead, 0, h2));
            Assert.Equal(0, bytesRead);
            ops.Cleanup("\\read-b.txt", h2);
            ops.CloseFile("\\read-b.txt", h2);
        }
    }

    [Fact]
    public async Task SetFileTime_and_MoveFile_on_clean_readWrite_handle_do_not_pollute_HasCommittedOnHandle()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var payload = Encoding.UTF8.GetBytes("clean-metadata-only-payload");
            using (var ms1 = new MemoryStream(payload))
                await backend.PutFileAsync("meta-ts.txt", ms1);
            using (var ms2 = new MemoryStream(payload))
                await backend.PutFileAsync("meta-mv.txt", ms2);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "CleanMetaTest", cts.Token);

            // 1. Clean GenericRead | GenericWrite handle calling SetFileTime + no-op SetAllocationSize releases _activeWrites
            //    so a concurrent shared reader succeeds (not SharingViolation).
            var hTs = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\meta-ts.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, hTs));
            Assert.Equal(DokanResult.Success, ops.SetFileTime("\\meta-ts.txt", null, null, new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc), hTs));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\meta-ts.txt", payload.Length, hTs));

            var readerTs = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\meta-ts.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readerTs));
            ops.Cleanup("\\meta-ts.txt", readerTs);
            ops.CloseFile("\\meta-ts.txt", readerTs);
            ops.Cleanup("\\meta-ts.txt", hTs);
            ops.CloseFile("\\meta-ts.txt", hTs);

            // 2. Clean GenericRead | GenericWrite | Delete handle calling MoveFile + no-op SetAllocationSize / SetEndOfFile releases _activeWrites
            //    so a concurrent shared reader on the moved path succeeds (not SharingViolation).
            var hMv = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\meta-mv.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, hMv));
            Assert.Equal(DokanResult.Success, ops.MoveFile("\\meta-mv.txt", "\\meta-mv-renamed.txt", replace: false, hMv));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\meta-mv-renamed.txt", payload.Length, hMv));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\meta-mv-renamed.txt", payload.Length, hMv));

            var readerMv = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\meta-mv-renamed.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readerMv));
            var readBuf = new byte[payload.Length];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\meta-mv-renamed.txt", readBuf, out var nRead, 0, readerMv));
            Assert.Equal(payload.Length, nRead);
            Assert.Equal(payload, readBuf);

            ops.Cleanup("\\meta-mv-renamed.txt", readerMv);
            ops.CloseFile("\\meta-mv-renamed.txt", readerMv);
            ops.Cleanup("\\meta-mv-renamed.txt", hMv);
            ops.CloseFile("\\meta-mv-renamed.txt", hMv);
        }
    }

    private sealed class GatedVaultBackend(IVaultBackend inner) : IVaultBackend
    {
        private volatile bool _pauseListChildren;
        private string? _pausePutPath;
        private string? _pausePostPutPath;
        private volatile bool _pauseReplace;
        private volatile bool _pauseDeleteEmptyDir;

        public TaskCompletionSource ListChildrenEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseListChildren { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PutEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePut { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PostPutEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePostPut { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReplaceEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseReplace { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DeleteEmptyDirEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDeleteEmptyDir { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ArmListChildrenPause()
        {
            ListChildrenEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseListChildren = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseListChildren = true;
        }

        public void ArmPutPause(string targetPath)
        {
            PutEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleasePut = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pausePutPath, targetPath);
        }

        public void ArmPostPutPause(string targetPath)
        {
            PostPutEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleasePostPut = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pausePostPutPath, targetPath);
        }

        public void ArmReplacePause()
        {
            ReplaceEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseReplace = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseReplace = true;
        }

        public void ArmDeleteEmptyDirPause()
        {
            DeleteEmptyDirEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReleaseDeleteEmptyDir = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseDeleteEmptyDir = true;
        }

        public VaultIndex Index => inner.Index;

        public async Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            if (_pauseListChildren)
            {
                _pauseListChildren = false;
                ListChildrenEntered.TrySetResult();
                await ReleaseListChildren.Task.WaitAsync(cancellationToken);
            }
            return await inner.ListChildrenAsync(directory, cancellationToken);
        }

        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
            PutVersionAsync(vaultPath, plaintext, expected, null, cancellationToken);

        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            var target = Volatile.Read(ref _pausePutPath);
            if (target is not null && string.Equals(vaultPath, target, StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _pausePutPath, null);
                PutEntered.TrySetResult();
                await ReleasePut.Task.WaitAsync(cancellationToken);
            }
            await inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
            var postTarget = Volatile.Read(ref _pausePostPutPath);
            if (postTarget is not null && string.Equals(vaultPath, postTarget, StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _pausePostPutPath, null);
                PostPutEntered.TrySetResult();
                await ReleasePostPut.Task.WaitAsync(cancellationToken);
            }
        }

        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);

        public async Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default)
        {
            if (_pauseReplace)
            {
                _pauseReplace = false;
                ReplaceEntered.TrySetResult();
                await ReleaseReplace.Task.WaitAsync(cancellationToken);
            }
            return await inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        }

        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public async Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            if (_pauseDeleteEmptyDir)
            {
                _pauseDeleteEmptyDir = false;
                DeleteEmptyDirEntered.TrySetResult();
                await ReleaseDeleteEmptyDir.Task.WaitAsync(cancellationToken);
            }
            return await inner.DeleteEmptyDirectoryAsync(vaultPath, cancellationToken);
        }
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Concurrent_FlushFileBuffers_and_MoveFile_replace_on_same_handle_never_skips_replacement()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new GatedVaultBackend(inner);
        await using (backend)
        {
            using (var seed1 = new MemoryStream(Encoding.UTF8.GetBytes("stale-dest-1")))
                await inner.PutFileAsync("dest1.txt", seed1);
            using (var seed2 = new MemoryStream(Encoding.UTF8.GetBytes("stale-dest-2")))
                await inner.PutFileAsync("dest2.txt", seed2);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ConcurrentFlushMove", cts.Token);

            // Ordering 1: MoveFile enters first and pauses inside LookupEntryAsync("dest1.txt") (ListChildrenAsync)
            // while FlushFileBuffers races on the same handle.
            var h1 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\src1.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, h1));
            var payload1 = Encoding.UTF8.GetBytes("fresh-payload-order-1");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\src1.tmp", payload1, out _, 0, h1));

            ops.InvalidateAllDirectories();
            backend.ArmListChildrenPause();

            var moveTask1 = Task.Run(() => ops.MoveFile("\\src1.tmp", "\\dest1.txt", replace: true, h1));
            await backend.ListChildrenEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var flushTask1 = Task.Run(() => ops.FlushFileBuffers("\\src1.tmp", h1));
            await Task.Delay(50);
            Assert.False(flushTask1.IsCompleted);

            backend.ReleaseListChildren.TrySetResult();
            Assert.Equal(DokanResult.Success, await moveTask1.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(DokanResult.Success, await flushTask1.WaitAsync(TimeSpan.FromSeconds(5)));

            ops.Cleanup("\\dest1.txt", h1);
            ops.CloseFile("\\dest1.txt", h1);

            Assert.Null(await inner.CurrentFileAsync("src1.tmp"));
            using (var read1 = new MemoryStream())
            {
                await inner.ReadFileAsync("dest1.txt", read1);
                Assert.Equal(payload1, read1.ToArray());
            }

            // Ordering 2: FlushFileBuffers enters first and pauses inside PutVersionAsync("src2.tmp")
            // while MoveFile(replace: true) races on the same handle.
            var h2 = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\src2.tmp", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, h2));
            var payload2 = Encoding.UTF8.GetBytes("fresh-payload-order-2");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\src2.tmp", payload2, out _, 0, h2));

            backend.ArmPutPause("src2.tmp");

            var flushTask2 = Task.Run(() => ops.FlushFileBuffers("\\src2.tmp", h2));
            await backend.PutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var moveTask2 = Task.Run(() => ops.MoveFile("\\src2.tmp", "\\dest2.txt", replace: true, h2));
            await Task.Delay(50);
            Assert.False(moveTask2.IsCompleted);

            backend.ReleasePut.TrySetResult();
            Assert.Equal(DokanResult.Success, await flushTask2.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(DokanResult.Success, await moveTask2.WaitAsync(TimeSpan.FromSeconds(5)));

            ops.Cleanup("\\dest2.txt", h2);
            ops.CloseFile("\\dest2.txt", h2);

            Assert.Null(await inner.CurrentFileAsync("src2.tmp"));
            using (var read2 = new MemoryStream())
            {
                await inner.ReadFileAsync("dest2.txt", read2);
                Assert.Equal(payload2, read2.ToArray());
            }
        }
    }

    [Fact]
    public async Task Concurrent_WriteFile_on_destination_during_server_side_MoveFile_replace_is_rejected_with_SharingViolation()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new GatedVaultBackend(inner);
        await using (backend)
        {
            using (var seedB = new MemoryStream(Encoding.UTF8.GetBytes("original-b-content")))
                await inner.PutFileAsync("b.txt", seedB);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MoveInFlightLock", cts.Token);

            // H_A creates and flushes a.txt so it holds a clean active write reservation on a.txt.
            var hA = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, hA));
            var payloadA = Encoding.UTF8.GetBytes("payload-from-a");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\a.txt", payloadA, out _, 0, hA));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\a.txt", hA));

            // H_B opens existing b.txt with read/write access (clean WriteSession, not yet in _activeWrites).
            var hB = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\b.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete | DokanFileAccess.WriteAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, hB));

            // Pause server-side ReplaceAsync while MoveFile(a.txt -> b.txt, replace: true) is in flight on H_A.
            backend.ArmReplacePause();
            var moveTask = Task.Run(() => ops.MoveFile("\\a.txt", "\\b.txt", replace: true, hA));
            await backend.ReplaceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // While ReplaceAsync is in flight, every conflicting operation on b.txt must fail with SharingViolation.
            Assert.Equal(DokanResult.SharingViolation, ops.WriteFile("\\b.txt", Encoding.UTF8.GetBytes("hijack-b"), out var bytesWrittenDuringMove, 0, hB));
            Assert.Equal(0, bytesWrittenDuringMove);
            Assert.Equal(DokanResult.SharingViolation, ops.SetFileTime("\\b.txt", null, null, new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc), hB));
            Assert.Equal(DokanResult.SharingViolation, ops.DeleteFile("\\b.txt", hB));

            var openDuringMove = new FakeFileInfo();
            Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\b.txt", DokanFileAccess.GenericRead, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, openDuringMove));

            // Both endpoints of the in-flight move are reported in-use.
            Assert.NotNull(ops.FindFileInUse('Z', "a.txt"));
            Assert.NotNull(ops.FindFileInUse('Z', "b.txt"));

            // Release ReplaceAsync -> MoveFile completes cleanly and transfers _activeWrites["b.txt"] to H_A.
            backend.ReleaseReplace.TrySetResult();
            Assert.Equal(DokanResult.Success, await moveTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // H_B still cannot claim _activeWrites["b.txt"] because H_A owns it.
            Assert.Equal(DokanResult.SharingViolation, ops.WriteFile("\\b.txt", Encoding.UTF8.GetBytes("post-move-hijack-b"), out var bytesWrittenAfterMove, 0, hB));
            Assert.Equal(0, bytesWrittenAfterMove);

            // H_A still owns b.txt and can write + flush a follow-up update cleanly.
            var payloadAv2 = Encoding.UTF8.GetBytes("payload-from-a-v2");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\b.txt", payloadAv2, out var writtenA, 0, hA));
            Assert.Equal(payloadAv2.Length, writtenA);
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\b.txt", hA));

            ops.Cleanup("\\b.txt", hB);
            ops.CloseFile("\\b.txt", hB);
            ops.Cleanup("\\b.txt", hA);
            ops.CloseFile("\\b.txt", hA);

            Assert.Null(await inner.CurrentFileAsync("a.txt"));
            using (var checkB = new MemoryStream())
            {
                await inner.ReadFileAsync("b.txt", checkB);
                Assert.Equal(payloadAv2, checkB.ToArray());
            }
        }
    }

    // ---------------------------------------------------------------- Round-10 final single-gate serialization & UsbAllowOtherSessions tests

    [Fact]
    public async Task UsbAllowOtherSessions_profile_equality_mount_options_and_brand_free_settings_toggle()
    {
        // 1. VaultProfile equality & GetHashCode track UsbAllowOtherSessions.
        var baseProfile = new VaultProfile
        {
            Id = "usb-shared-1",
            Name = "SharedUsbVault",
            EncryptedFolder = VaultStorage.GoogleDrivePrefix + "usb-shared-" + Guid.NewGuid().ToString("N"),
            DrivePath = "/My Drive/CryptDrive/SharedUsbVault",
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "explorer", "SharedUsbVault"),
            UsbDriveMount = false,
            UsbDriveLetter = "",
            UsbAllowOtherSessions = false
        };
        var same = baseProfile with { };
        var toggled = baseProfile with { UsbAllowOtherSessions = true };
        Assert.Equal(baseProfile, same);
        Assert.Equal(baseProfile.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(baseProfile, toggled);

        // 2. DokanUsbDriveProvider.EffectiveMountOptions switches between RemovableDrive|CurrentSession and RemovableDrive.
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var defaultProvider = new DokanUsbDriveProvider(backend, "opt-1", "OptDefault");
            Assert.Equal(DokanOptions.RemovableDrive | DokanOptions.CurrentSession, defaultProvider.EffectiveMountOptions);

            using var sharedProvider = new DokanUsbDriveProvider(backend, "opt-2", "OptShared", allowOtherSessions: true);
            Assert.Equal(DokanOptions.RemovableDrive, sharedProvider.EffectiveMountOptions);
        }

        // 3. VaultSettingsSheet renders UsbAllowOtherSessionsToggle brand-free, tracks UsbDriveMount enabled state, and persists on Apply.
        var vaultDir = Path.Combine(_root, "ui-shared-vault");
        Directory.CreateDirectory(vaultDir);
        VaultStorage.Register(new WindowPagesTests.DriveFolder(baseProfile.EncryptedFolder, vaultDir));

        AppSettings.PathForTesting.Value = Path.Combine(_root, "ui-shared-settings.json");
        new AppSettings { Vaults = [baseProfile] }.Save();
        Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
        StoreLicense.LicensedForTesting.Value = true;
        VaultCatalog.ExperimentalFeaturesForTesting.Value = false;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;

        try
        {
            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var settingsWin = window.BuildVaultSettingsWindow(baseProfile.Id);
                    Assert.NotNull(settingsWin);
                    var expCard = FindByAutomationId<Border>(settingsWin!, "VaultSettingsExperimental");
                    Assert.NotNull(expCard);

                    var cardText = CollectText(expCard!);
                    Assert.Contains("サンドボックス・バックグラウンド サービスからのアクセスを許可", cardText);
                    Assert.Contains("隔離された開発ツールや Windows サービスからもこのドライブ文字にアクセスできるようにします（共用 PC ではオフ推奨）", cardText);
                    Assert.DoesNotContain("Codex", cardText, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Jellyfin", cardText, StringComparison.OrdinalIgnoreCase);

                    const string subOptionDisabledReason = "「仮想 USB ドライブとしてマウント」をオンにすると設定できます";
                    var usbToggle = FindByAutomationId<ToggleButton>(expCard!, "UsbDriveMountToggle");
                    var subOptions = FindByAutomationId<StackPanel>(expCard!, "UsbDriveSubOptions");
                    var letterCombo = FindByAutomationId<ComboBox>(expCard!, "UsbDriveLetterCombo");
                    var sharedToggle = FindByAutomationId<ToggleButton>(expCard!, "UsbAllowOtherSessionsToggle");
                    var applyBtn = FindByAutomationId<Button>(settingsWin!, "VaultSettingsApplyButton");
                    Assert.NotNull(usbToggle);
                    Assert.NotNull(subOptions);
                    Assert.NotNull(letterCombo);
                    Assert.NotNull(sharedToggle);
                    Assert.NotNull(applyBtn);
                    var labelPanels = subOptions!.Children.OfType<Grid>().Select(row => row.Children[0]).ToList();
                    Assert.Equal(2, labelPanels.Count);

                    // Sub-options stay visible and greyed out (without double-dimming) while UsbDriveMount is off.
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.Equal(1.0, subOptions.Opacity);
                    Assert.False(letterCombo!.IsEnabled);
                    Assert.Equal(1.0, letterCombo.Opacity);
                    Assert.Equal(subOptionDisabledReason, letterCombo.ToolTip as string);
                    Assert.False(sharedToggle!.IsEnabled);
                    Assert.Equal(subOptionDisabledReason, sharedToggle.ToolTip as string);
                    Assert.All(labelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));

                    // Turning UsbDriveMount on enables sub-options and restores full label opacity.
                    usbToggle!.IsChecked = true;
                    usbToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.Equal(1.0, subOptions.Opacity);
                    Assert.True(letterCombo.IsEnabled);
                    Assert.Null(letterCombo.ToolTip);
                    Assert.True(sharedToggle.IsEnabled);
                    Assert.Null(sharedToggle.ToolTip);
                    Assert.All(labelPanels, label => Assert.Equal(1.0, label.Opacity));

                    // Turning UsbDriveMount back off keeps sub-options visible and greys them out again.
                    usbToggle.IsChecked = false;
                    usbToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.Equal(1.0, subOptions.Opacity);
                    Assert.False(letterCombo.IsEnabled);
                    Assert.Equal(1.0, letterCombo.Opacity);
                    Assert.Equal(subOptionDisabledReason, letterCombo.ToolTip as string);
                    Assert.False(sharedToggle.IsEnabled);
                    Assert.Equal(subOptionDisabledReason, sharedToggle.ToolTip as string);
                    Assert.All(labelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));

                    // Turn both on and click OK（設定を適用） -> persisted in settings.json.
                    usbToggle.IsChecked = true;
                    usbToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.True(letterCombo.IsEnabled);
                    Assert.True(sharedToggle.IsEnabled);
                    sharedToggle.IsChecked = true;
                    sharedToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(Assert.Single(AppSettings.Load().Vaults).UsbAllowOtherSessions);

                    applyBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    WaitForDispatcherCondition(() => window.OpenVaultSettingsIdForTesting is null, TimeSpan.FromSeconds(5));

                    var saved = Assert.Single(AppSettings.Load().Vaults);
                    Assert.True(saved.UsbDriveMount);
                    Assert.True(saved.UsbAllowOtherSessions);
                }
                finally
                {
                    window.AllowClose = true;
                    window.Close();
                }
            });
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            VaultCatalog.ExperimentalFeaturesForTesting.Value = null;
            StoreLicense.LicensedForTesting.Value = null;
            Google.GoogleAccount.SignedInForTesting.Value = null;
            AppSettings.PathForTesting.Value = null;
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public async Task Cleanup_DeletePending_on_directory_blocks_concurrent_MoveFile_and_never_recursively_deletes_children()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new GatedVaultBackend(inner);
        await using (backend)
        {
            await inner.AddDirectoryAsync("dir-empty");
            await inner.AddDirectoryAsync("dir-raced");
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("outsider-file")))
                await inner.PutFileAsync("outsider.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "DirDeleteGuard", cts.Token);

            // 1. In-flight directory Cleanup(DeletePending) reserves _movesInFlight and rejects concurrent MoveFile & CreateFile under it.
            var dirInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\dir-empty", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirInfo));
            Assert.Equal(DokanResult.Success, ops.DeleteDirectory("\\dir-empty", dirInfo));
            dirInfo.DeletePending = true;

            backend.ArmDeleteEmptyDirPause();
            var cleanupTask = Task.Run(() => ops.Cleanup("\\dir-empty", dirInfo));
            await backend.DeleteEmptyDirEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var moveHandle = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\outsider.txt", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveHandle));
            Assert.Equal(DokanResult.SharingViolation, ops.MoveFile("\\outsider.txt", "\\dir-empty\\moved.txt", replace: false, moveHandle));
            ops.Cleanup("\\outsider.txt", moveHandle);
            ops.CloseFile("\\outsider.txt", moveHandle);

            var createInDeleting = new FakeFileInfo();
            Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\dir-empty\\new.txt", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, createInDeleting));

            backend.ReleaseDeleteEmptyDir.TrySetResult();
            await cleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
            ops.CloseFile("\\dir-empty", dirInfo);

            // dir-empty was genuinely empty and got deleted; outsider.txt survived.
            Assert.DoesNotContain(await inner.ListChildrenNowAsync(""), e => e.Path.Equals("dir-empty", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(await inner.CurrentFileAsync("outsider.txt"));

            // 2. Non-recursive safety: if a child appears in dir-raced after DeleteDirectory succeeded, Cleanup(DeletePending) MUST NOT delete dir-raced or its child.
            var racedInfo = new FakeFileInfo { IsDirectory = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\dir-raced", DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, racedInfo));
            Assert.Equal(DokanResult.Success, ops.DeleteDirectory("\\dir-raced", racedInfo));

            var survivorPayload = Encoding.UTF8.GetBytes("must-never-be-recursively-deleted");
            using (var childMs = new MemoryStream(survivorPayload))
                await inner.PutFileAsync("dir-raced/keep.txt", childMs);

            racedInfo.DeletePending = true;
            ops.Cleanup("\\dir-raced", racedInfo);
            ops.CloseFile("\\dir-raced", racedInfo);

            var survivor = await inner.CurrentFileAsync("dir-raced/keep.txt");
            Assert.NotNull(survivor);
            using (var verifyMs = new MemoryStream())
            {
                await inner.ReadFileAsync("dir-raced/keep.txt", verifyMs);
                Assert.Equal(survivorPayload, verifyMs.ToArray());
            }
        }
    }

    [Fact]
    public async Task Overlapped_ReadFile_waiting_on_streaming_eager_commit_reads_committed_bytes_and_SetFileTime_serializes_with_commit()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new GatedVaultBackend(inner);
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "SingleGateRace", cts.Token);

            // 1. Streaming > 16 MiB eager commit races with overlapped ReadFile and SetFileTime on the same handle.
            const int totalLen = 17 * 1024 * 1024;
            const int chunkSize = 1024 * 1024;
            var firstChunk = new byte[chunkSize];
            RandomNumberGenerator.Fill(firstChunk);
            var fillChunk = new byte[chunkSize];
            Array.Fill(fillChunk, (byte)0x5A);

            var streamInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\stream-race.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, streamInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\stream-race.bin", totalLen, streamInfo));

            // Write first 16 chunks (0..15 MiB).
            for (var i = 0; i < 16; i++)
            {
                var buf = i == 0 ? firstChunk : fillChunk;
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\stream-race.bin", buf, out var w, (long)i * chunkSize, streamInfo));
                Assert.Equal(chunkSize, w);
            }

            // Pause PutVersionAsync right before returning on the final eager-commit chunk (16..17 MiB).
            backend.ArmPostPutPause("stream-race.bin");
            var finalWriteTask = Task.Run(() => ops.WriteFile("\\stream-race.bin", fillChunk, out var w, 16L * chunkSize, streamInfo) == DokanResult.Success && w == chunkSize);
            await backend.PostPutEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // While WriteFile holds WriteSession._gate through CommitSessionAsync, start concurrent ReadFile and SetFileTime.
            var readBuf = new byte[4096];
            var targetUtc = new DateTime(2024, 9, 10, 11, 12, 13, DateTimeKind.Utc);
            var readTask = Task.Run(() =>
            {
                var st = ops.ReadFile("\\stream-race.bin", readBuf, out var nRead, 0, streamInfo);
                return (Status: st, BytesRead: nRead);
            });
            var timeTask = Task.Run(() => ops.SetFileTime("\\stream-race.bin", null, null, targetUtc, streamInfo));

            await Task.Delay(50);
            Assert.False(readTask.IsCompleted);
            Assert.False(timeTask.IsCompleted);

            // Release streaming commit -> ReadFile falls back cleanly to committed revision (never 0-byte EOF) and SetFileTime applies timestamp.
            backend.ReleasePostPut.TrySetResult();
            Assert.True(await finalWriteTask.WaitAsync(TimeSpan.FromSeconds(10)));
            var readResult = await readTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DokanResult.Success, readResult.Status);
            Assert.Equal(readBuf.Length, readResult.BytesRead);
            Assert.Equal(firstChunk[..readBuf.Length], readBuf);
            Assert.Equal(DokanResult.Success, await timeTask.WaitAsync(TimeSpan.FromSeconds(10)));

            ops.Cleanup("\\stream-race.bin", streamInfo);
            ops.CloseFile("\\stream-race.bin", streamInfo);

            var committed = await inner.CurrentFileAsync("stream-race.bin");
            Assert.NotNull(committed);
            Assert.Equal(totalLen, committed!.PlaintextSize);
            Assert.True(Math.Abs((committed.ModifiedUtc.UtcDateTime - targetUtc).TotalSeconds) < 1.0,
                $"Expected timestamp {targetUtc:O}, got {committed.ModifiedUtc.UtcDateTime:O}");

            // 2. LookupEntryAsync hides dual-reserved oldPath while MoveFile(replace: true) on an uncommitted file is committing newPath.
            using (var seedTarget = new MemoryStream(Encoding.UTF8.GetBytes("old-target-content")))
                await inner.PutFileAsync("replace-dest.txt", seedTarget);
            ops.InvalidateAllDirectories();

            var srcInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\dual-src.tmp", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, srcInfo));
            var srcPayload = Encoding.UTF8.GetBytes("new-replaced-payload");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\dual-src.tmp", srcPayload, out _, 0, srcInfo));

            backend.ArmPutPause("replace-dest.txt");
            var replaceMoveTask = Task.Run(() => ops.MoveFile("\\dual-src.tmp", "\\replace-dest.txt", replace: true, srcInfo));
            await backend.PutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // LookupEntryAsync via GetFileInformation / Open(ReadAttributes) must NOT expose dual-reserved oldPath as a ghost file.
            Assert.Equal(DokanResult.FileNotFound, ops.GetFileInformation("\\dual-src.tmp", out _, new FakeFileInfo()));
            Assert.Equal(DokanResult.FileNotFound, ops.CreateFile("\\dual-src.tmp", DokanFileAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
            // But creating a new file at oldPath mid-commit is still blocked with SharingViolation.
            Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\dual-src.tmp", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));

            backend.ReleasePut.TrySetResult();
            Assert.Equal(DokanResult.Success, await replaceMoveTask.WaitAsync(TimeSpan.FromSeconds(5)));

            ops.Cleanup("\\replace-dest.txt", srcInfo);
            ops.CloseFile("\\replace-dest.txt", srcInfo);

            Assert.Null(await inner.CurrentFileAsync("dual-src.tmp"));
            using (var checkDest = new MemoryStream())
            {
                await inner.ReadFileAsync("replace-dest.txt", checkDest);
                Assert.Equal(srcPayload, checkDest.ToArray());
            }
        }
    }

    private sealed class BlockingFailingPreloadBackend(IVaultBackend inner) : IVaultBackend
    {
        public TaskCompletionSource PreloadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePreload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);

        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            PreloadEntered.TrySetResult();
            await ReleasePreload.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            throw new IOException("simulated preload failure");
        }

        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken cancellationToken = default) => inner.ChangedDirectoriesAsync(cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Failed_WriteFile_preload_releases_activeWrite_inside_session_gate_without_stripping_next_write_reservation()
    {
        var (inner, _) = CreateTestBackend();
        using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("existing preload payload")))
            await inner.PutFileAsync("preload-race.txt", seed);

        var backend = new BlockingFailingPreloadBackend(inner);
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "PreloadGateRace", cts.Token);

            var handleInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\preload-race.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleInfo));

            // 1. Start WriteFile which enters session._gate, claims _activeWrites, and blocks in preload OpenReadAsync.
            var writeTask = Task.Run(() => ops.WriteFile("\\preload-race.txt", "PATCH"u8.ToArray(), out _, 0, handleInfo));
            await backend.PreloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. Queue SetEndOfFile(0) on the same handle so it waits on session._gate.
            var truncateTask = Task.Run(() => ops.SetEndOfFile("\\preload-race.txt", 0, handleInfo));
            await Task.Delay(50);

            // 3. Release preload to throw IOException; WriteFile must release _activeWrites BEFORE ExitGate so SetEndOfFile(0)'s reservation stays intact.
            backend.ReleasePreload.TrySetResult();

            var writeStatus = await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(DokanResult.Success, writeStatus);
            Assert.Equal(DokanResult.Success, await truncateTask.WaitAsync(TimeSpan.FromSeconds(5)));

            // 4. Verify _activeWrites reservation from SetEndOfFile(0) is still held: a second writer handle gets SharingViolation.
            var secondInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\preload-race.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, secondInfo));

            ops.Cleanup("\\preload-race.txt", handleInfo);
            ops.CloseFile("\\preload-race.txt", handleInfo);

            var finalEntry = await inner.CurrentFileAsync("preload-race.txt");
            Assert.NotNull(finalEntry);
            Assert.Equal(0, finalEntry!.PlaintextSize);
        }
    }

    [Fact]
    public void TrayApplication_bridge_mode_tracking_handles_live_Dokan_install_and_missing_simulation()
    {
        var prevSim = DokanUsbDriveProvider.SimulateDriverMissing;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevKind = MsixPackage.KindForTesting.Value;
        try
        {
            MsixPackage.KindForTesting.Value = PackageKind.None;
            DokanUsbDriveProvider.SimulateDriverMissing = false;

            var vault = new VaultProfile
            {
                Id = "bridge-mode-1", Name = "ModeVault", EncryptedFolder = "googledrive:bm1",
                ExplorerSync = true, SyncFolder = @"C:\Vaults\ModeVault", UsbDriveMount = true
            };
            var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault };

            // Running in Explorer mode (VirtualUsb = false) while Dokan is NOT installed -> keep running, keep SyncRoot.
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = false;
            Assert.False(TrayApplication.ShouldStopBridge(vault, runningVirtualUsb: false, wanted));
            Assert.False(TrayApplication.ShouldHideFormerSyncRoot(vault, runningVirtualUsb: false, wanted));
            Assert.True(TrayApplication.BridgeOwnsExplorerSyncRoot(vault, virtualUsb: false));

            // Dokan gets installed live -> running Explorer bridge MUST stop & hide its former SyncRoot,
            // while BridgeOwnsExplorerSyncRoot still reflects the old bridge's ownership until it drains.
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            Assert.True(TrayApplication.ShouldStopBridge(vault, runningVirtualUsb: false, wanted));
            Assert.True(TrayApplication.ShouldHideFormerSyncRoot(vault, runningVirtualUsb: false, wanted));
            Assert.True(TrayApplication.BridgeOwnsExplorerSyncRoot(vault, virtualUsb: false));
            Assert.False(TrayApplication.BridgeOwnsExplorerSyncRoot(vault, virtualUsb: true));

            // Replacement bridge starts in VirtualUsb = true -> steady state.
            Assert.False(TrayApplication.ShouldStopBridge(vault, runningVirtualUsb: true, wanted));
            Assert.False(TrayApplication.ShouldHideFormerSyncRoot(vault, runningVirtualUsb: true, wanted));

            // SimulateDriverMissing turns on (without DriverInstalledForTesting override) -> VirtualUsb bridge MUST stop & switch back to Explorer.
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            DokanUsbDriveProvider.SimulateDriverMissing = true;
            Assert.False(DokanUsbDriveProvider.IsDriverInstalled);
            Assert.True(TrayApplication.ShouldStopBridge(vault, runningVirtualUsb: true, wanted));
            Assert.False(TrayApplication.ShouldHideFormerSyncRoot(vault, runningVirtualUsb: true, wanted));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            DokanUsbDriveProvider.SimulateDriverMissing = prevSim;
            MsixPackage.KindForTesting.Value = prevKind;
        }
    }

    [Fact]
    public void SimulateDriverMissing_and_dev_no_dokan_and_General_toggle_are_dev_only_and_ignored_in_Store()
    {
        var prevDevEnv = Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar);
        var prevSim = DokanUsbDriveProvider.SimulateDriverMissing;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevKind = MsixPackage.KindForTesting.Value;
        var prevDevMode = VaultCatalog.IsDevModeForTesting.Value;
        var prevSettingsPath = AppSettings.PathForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        try
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = null;
            DokanUsbDriveProvider.SimulateDriverMissing = false;
            MsixPackage.KindForTesting.Value = PackageKind.None;
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, null);

            // 1. --dev-no-dokan is stripped in all builds and ignored under Store identity or StoreBuild.
            Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-no-dokan"], hasStoreIdentity: true, storeBuild: false));
            Assert.False(DokanUsbDriveProvider.SimulateDriverMissing);
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-no-dokan"], hasStoreIdentity: false, storeBuild: true));
            Assert.False(DokanUsbDriveProvider.SimulateDriverMissing);
            Assert.Null(Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));

            // 2. Non-Store dev run activates SimulateDriverMissing and PLAINDRIVE_DEV_MODE=1.
            var mountedChangedCount = 0;
            Action onChanged = () => mountedChangedCount++;
            DokanUsbDriveProvider.MountedDrivesChanged += onChanged;
            try
            {
                Assert.Equal(["gui"], Program.ApplyDevLaunchFlags(["gui", "--dev-no-dokan"], hasStoreIdentity: false, storeBuild: false));
                Assert.True(DokanUsbDriveProvider.SimulateDriverMissing);
                Assert.False(DokanUsbDriveProvider.IsDriverInstalled);
                Assert.Equal("1", Environment.GetEnvironmentVariable(AppBrand.DevModeEnvVar));
                Assert.Equal(1, mountedChangedCount);
            }
            finally
            {
                DokanUsbDriveProvider.MountedDrivesChanged -= onChanged;
            }

            // 3. Store package identity forces SimulateDriverMissing getter to false and ignores setter writes.
            MsixPackage.KindForTesting.Value = PackageKind.Store;
            Assert.False(DokanUsbDriveProvider.SimulateDriverMissing);
            DokanUsbDriveProvider.SimulateDriverMissing = false;
            MsixPackage.KindForTesting.Value = PackageKind.None;
            // Setter was ignored while HasStoreIdentity == true, so underlying dev flag is unchanged until cleared in non-Store mode.
            Assert.True(DokanUsbDriveProvider.SimulateDriverMissing);
            DokanUsbDriveProvider.SimulateDriverMissing = false;
            Assert.False(DokanUsbDriveProvider.SimulateDriverMissing);

            // 4. BuildGeneral shows SimulateMissingDokanToggle ONLY when IsDevMode == true.
            AppSettings.PathForTesting.Value = Path.Combine(_root, "dev-general-settings.json");
            new AppSettings().Save();
            StoreLicense.LicensedForTesting.Value = true;

            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);

                VaultCatalog.IsDevModeForTesting.Value = false;
                var prodWin = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var prodPage = prodWin.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    Assert.Null(FindByAutomationId<ToggleButton>(prodPage, "SimulateMissingDokanToggle"));
                }
                finally
                {
                    prodWin.AllowClose = true;
                    prodWin.Close();
                }

                VaultCatalog.IsDevModeForTesting.Value = true;
                var devWin = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                var settingsChangedCount = 0;
                devWin.SettingsChanged += () => settingsChangedCount++;
                try
                {
                    var devPage = devWin.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    var simToggle = FindByAutomationId<ToggleButton>(devPage, "SimulateMissingDokanToggle");
                    Assert.NotNull(simToggle);
                    Assert.False(simToggle!.IsChecked);

                    simToggle.IsChecked = true;
                    simToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.True(DokanUsbDriveProvider.SimulateDriverMissing);
                    Assert.False(DokanUsbDriveProvider.IsDriverInstalled);
                    Assert.Equal(1, settingsChangedCount);

                    // After Refresh(), the toggle reflects the updated state.
                    var refreshedPage = devWin.BuildPageForTesting(CryptDriveWindow.Page.General, CryptDriveWindow.DefaultWidth);
                    var refreshedToggle = FindByAutomationId<ToggleButton>(refreshedPage, "SimulateMissingDokanToggle");
                    Assert.NotNull(refreshedToggle);
                    Assert.True(refreshedToggle!.IsChecked);
                }
                finally
                {
                    devWin.AllowClose = true;
                    devWin.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppBrand.DevModeEnvVar, prevDevEnv);
            DokanUsbDriveProvider.SimulateDriverMissing = prevSim;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            MsixPackage.KindForTesting.Value = prevKind;
            VaultCatalog.IsDevModeForTesting.Value = prevDevMode;
            AppSettings.PathForTesting.Value = prevSettingsPath;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            Loc.SetForTesting(Loc.Source);
        }
    }

    private static string CollectText(DependencyObject root)
    {
        var sb = new StringBuilder();
        void Walk(DependencyObject node)
        {
            if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) sb.AppendLine(tb.Text);
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                Walk(child);
        }
        Walk(root);
        return sb.ToString();
    }

    private static Button? FindButtonByText(DependencyObject root, string text)
    {
        if (root is Button btn)
        {
            if (btn.Content is string s && s == text) return btn;
            if (btn.Content is DependencyObject d && CollectText(d).Contains(text)) return btn;
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (FindButtonByText(child, text) is { } found) return found;
        }
        return null;
    }

    private static void WaitForDispatcherCondition(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (!condition()) Thread.Sleep(15);
        }
        Assert.True(condition(), "Timed out waiting for async UI action on STA dispatcher.");
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
    {
        if (root is T match && AutomationProperties.GetAutomationId(root) == automationId) return match;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (FindByAutomationId<T>(child, automationId) is { } found) return found;
        }
        return null;
    }

    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                test();
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the STA test did not finish");
        failure?.Throw();
    }

    [Fact]
    public void DriverAvailabilityChanged_fires_on_live_transitions_and_DokanNet_notice_matches_upstream()
    {
        var driverEvents = 0;
        var mountEvents = 0;
        Action onDriver = () => Interlocked.Increment(ref driverEvents);
        Action onMount = () => Interlocked.Increment(ref mountEvents);
        DokanUsbDriveProvider.DriverAvailabilityChanged += onDriver;
        DokanUsbDriveProvider.MountedDrivesChanged += onMount;
        try
        {
            // Establish known baseline (false), then reset counters.
            DokanUsbDriveProvider.ObserveDriverAvailability(false);
            Interlocked.Exchange(ref driverEvents, 0);
            Interlocked.Exchange(ref mountEvents, 0);

            Assert.False(DokanUsbDriveProvider.ObserveDriverAvailability(false));
            Assert.Equal(0, Volatile.Read(ref driverEvents));
            Assert.Equal(0, Volatile.Read(ref mountEvents));

            Assert.True(DokanUsbDriveProvider.ObserveDriverAvailability(true));
            Assert.Equal(1, Volatile.Read(ref driverEvents));
            Assert.Equal(1, Volatile.Read(ref mountEvents));

            Assert.False(DokanUsbDriveProvider.ObserveDriverAvailability(true));
            Assert.Equal(1, Volatile.Read(ref driverEvents));

            Assert.True(DokanUsbDriveProvider.ObserveDriverAvailability(false));
            Assert.Equal(2, Volatile.Read(ref driverEvents));
            Assert.Equal(2, Volatile.Read(ref mountEvents));
        }
        finally
        {
            DokanUsbDriveProvider.DriverAvailabilityChanged -= onDriver;
            DokanUsbDriveProvider.MountedDrivesChanged -= onMount;
        }

        // Verify verbatim upstream DokanNet copyright holders in THIRD-PARTY-NOTICES.txt and OpenSourceDocument().
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? noticesPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "THIRD-PARTY-NOTICES.txt");
            if (File.Exists(candidate)) { noticesPath = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(noticesPath);
        var notices = File.ReadAllText(noticesPath!);
        Assert.Contains("Adrien J.", notices);
        Assert.Contains("Maxime C.", notices);
        Assert.Contains("Hiroki Asakawa", notices);
        Assert.Contains("Copyright (C) 2025 Dokan-dev", notices);

        OnSta(() =>
        {
            var doc = CryptDriveWindow.OpenSourceDocument();
            var allText = string.Join("\n", CollectTextBlocks(doc));
            Assert.Contains("Adrien J.", allText);
            Assert.Contains("Maxime C.", allText);
            Assert.Contains("Hiroki Asakawa", allText);
            Assert.Contains("Copyright (C) 2025 Dokan-dev", allText);
        });
    }

    private static IEnumerable<string> CollectTextBlocks(DependencyObject root)
    {
        if (root is TextBlock tb) yield return tb.Text;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            foreach (var text in CollectTextBlocks(child)) yield return text;
        }
    }

    [Fact]
    public void TryResolveMountedUsbFilePath_resolves_mounted_virtual_usb_file_and_rejects_unmounted_or_standard()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounted = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            var usbVault = new VaultProfile
            {
                Id = "usb-open-1",
                Name = "UsbVault",
                EncryptedFolder = "googledrive:usb-open-1",
                DrivePath = "/My Drive/UsbVault",
                ExplorerSync = true,
                SyncFolder = @"C:\Vaults\UsbVault",
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };
            var standardVault = usbVault with { Id = "std-open-1", UsbDriveMount = false };

            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>
            {
                [usbVault.Id] = 'z',
                [standardVault.Id] = 'Y'
            };

            Assert.Equal(@"Z:\folder\video.mp4", VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, "folder/video.mp4"));
            Assert.Equal(@"Z:\folder\video.mp4", VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, "/folder/video.mp4"));
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, ""));
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, "../escape.mp4"));
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(standardVault, "folder/video.mp4"));
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(null, "folder/video.mp4"));

            // Unmounted vault returns null.
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>();
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, "folder/video.mp4"));

            // Missing driver returns null even if mounted map has an entry.
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [usbVault.Id] = 'Z' };
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = false;
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbFilePath(usbVault, "folder/video.mp4"));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounted;
        }
    }

    // ---------------------------------------------------------------- Release Audit Regression Tests (A-01..A-08, B-1..B-2, C-1..C-8)

    private sealed class NullCurrentFileAfterPutBackend(IVaultBackend inner) : IVaultBackend
    {
        public bool ReturnNullCurrentFile { get; set; }
        public bool ReturnEmptyChildren { get; set; }
        public List<VaultEntry?> PutExpectedEntries { get; } = [];
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) =>
            ReturnEmptyChildren ? Task.FromResult<IReadOnlyList<VaultEntry>>([]) : inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) =>
            ReturnEmptyChildren ? Task.FromResult<IReadOnlyList<VaultEntry>>([]) : inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default)
        {
            PutExpectedEntries.Add(expected);
            await inner.PutVersionAsync(vaultPath, plaintext, expected, cancellationToken).ConfigureAwait(false);
            if (ReturnNullCurrentFile) inner.Index.Entries.Clear();
        }
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            PutExpectedEntries.Add(expected);
            await inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken).ConfigureAwait(false);
            if (ReturnNullCurrentFile) inner.Index.Entries.Clear();
        }
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteEmptyDirectoryAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            ReturnNullCurrentFile ? Task.FromResult<VaultEntry?>(null) : inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task A01_Streaming_FlushFileBuffers_commits_durably_propagates_errors_and_preserves_committed_size()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new FailOncePutBackend(inner) { FailCount = 0 };
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "StreamFlush", cts.Token);

            const int chunkSize = 1024 * 1024;
            const int totalLen = 17 * chunkSize;
            var chunk = new byte[chunkSize];
            RandomNumberGenerator.Fill(chunk);

            // 1a. Pre-sized >16 MiB stream reaching declaredEndOfFile commits durably during FlushFileBuffers (before Cleanup).
            var preInfo = new FakeFileInfo { PagingIo = true };
            var preOpenInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\presized-complete.bin", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, preOpenInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\presized-complete.bin", totalLen, preOpenInfo));
            preInfo.Context = preOpenInfo.Context;
            for (var i = 0; i < 17; i++)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\presized-complete.bin", chunk, out var w, (long)i * chunkSize, preInfo));
                Assert.Equal(chunkSize, w);
            }
            Assert.Null(await inner.CurrentFileAsync("presized-complete.bin"));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\presized-complete.bin", preOpenInfo));

            var committed = await inner.CurrentFileAsync("presized-complete.bin");
            Assert.NotNull(committed);
            Assert.Equal(totalLen, committed!.PlaintextSize);

            // Subsequent WriteFile on the same open handle must see the committed 17 MiB size (reject >16 MiB preload with NotImplemented, never overwrite as 0-byte).
            Assert.Equal(DokanResult.NotImplemented, ops.WriteFile("\\presized-complete.bin", new byte[16], out _, 0, preOpenInfo));
            ops.Cleanup("\\presized-complete.bin", preOpenInfo);
            ops.CloseFile("\\presized-complete.bin", preOpenInfo);

            var stillIntact = await inner.CurrentFileAsync("presized-complete.bin");
            Assert.NotNull(stillIntact);
            Assert.Equal(totalLen, stillIntact!.PlaintextSize);

            // 1b. Backend upload failure during pre-sized >16 MiB streaming FlushFileBuffers propagates synchronously.
            backend.FailCount = backend.PutCalls + 1;
            var failOpenInfo = new FakeFileInfo();
            var failPagingInfo = new FakeFileInfo { PagingIo = true };
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\stream-flush-fail.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, failOpenInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\stream-flush-fail.bin", totalLen, failOpenInfo));
            failPagingInfo.Context = failOpenInfo.Context;
            NtStatus writeErr = DokanResult.Success;
            for (var i = 0; i < 17; i++)
            {
                writeErr = ops.WriteFile("\\stream-flush-fail.bin", chunk, out _, (long)i * chunkSize, failPagingInfo);
                if (writeErr != DokanResult.Success) break;
            }
            var flushStatus = ops.FlushFileBuffers("\\stream-flush-fail.bin", failOpenInfo);
            Assert.True(writeErr != DokanResult.Success || flushStatus != DokanResult.Success);
            Assert.NotEqual(DokanResult.Success, flushStatus);
            ops.Cleanup("\\stream-flush-fail.bin", failOpenInfo);
            ops.CloseFile("\\stream-flush-fail.bin", failOpenInfo);
            Assert.Null(await inner.CurrentFileAsync("stream-flush-fail.bin"));

            // 2. Undeclared-EOF >16 MiB stream calling FlushFileBuffers at 17 MiB keeps the pipe open; writing 4 MiB more + Cleanup commits full 21 MiB intact.
            backend.FailCount = 0;
            var openEndedInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\open-ended.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, openEndedInfo));
            for (var i = 0; i < 17; i++)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\open-ended.bin", chunk, out var w, (long)i * chunkSize, openEndedInfo));
                Assert.Equal(chunkSize, w);
            }
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\open-ended.bin", openEndedInfo));
            Assert.Null(await inner.CurrentFileAsync("open-ended.bin"));

            for (var i = 17; i < 21; i++)
            {
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\open-ended.bin", chunk, out var w, (long)i * chunkSize, openEndedInfo));
                Assert.Equal(chunkSize, w);
            }
            ops.Cleanup("\\open-ended.bin", openEndedInfo);
            ops.CloseFile("\\open-ended.bin", openEndedInfo);

            var openEndedEntry = await inner.CurrentFileAsync("open-ended.bin");
            Assert.NotNull(openEndedEntry);
            Assert.Equal(21L * chunkSize, openEndedEntry!.PlaintextSize);

            // 3. <=16 MiB pre-sized RAM file (SetEndOfFile(8 MiB) + Write(1 MiB) + FlushFileBuffers) must NOT prematurely publish half-written zeroes.
            const int ramPreSizedLen = 8 * chunkSize;
            var smallPreInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ram-presized.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, smallPreInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\ram-presized.bin", ramPreSizedLen, smallPreInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ram-presized.bin", chunk, out _, 0, smallPreInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ram-presized.bin", smallPreInfo));
            Assert.Null(await inner.CurrentFileAsync("ram-presized.bin"));

            for (var i = 1; i < 8; i++)
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\ram-presized.bin", chunk, out _, (long)i * chunkSize, smallPreInfo));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ram-presized.bin", smallPreInfo));
            var smallPreEntry = await inner.CurrentFileAsync("ram-presized.bin");
            Assert.NotNull(smallPreEntry);
            Assert.Equal(ramPreSizedLen, smallPreEntry!.PlaintextSize);
            ops.Cleanup("\\ram-presized.bin", smallPreInfo);
            ops.CloseFile("\\ram-presized.bin", smallPreInfo);
        }

        // 4. Confirmed VaultEntry recovery: even when Index.Entries is cleared *after* PUT and CurrentFileAsync returns null,
        // CommitSessionAsync recovers the newly committed entry via ListChildrenNowAsync so subsequent same-handle edits keep confirmed revision binding.
        var (innerFallback, _) = CreateTestBackend();
        var fallbackBackend = new NullCurrentFileAfterPutBackend(innerFallback);
        await using (fallbackBackend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("rev1")))
                await innerFallback.PutFileAsync("fallback.txt", seed);
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(fallbackBackend, "FallbackCommit", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\fallback.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));
            fallbackBackend.ReturnNullCurrentFile = true;

            var v2 = Encoding.UTF8.GetBytes("rev2-first");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\fallback.txt", v2, out _, 0, info));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\fallback.txt", info));

            var v3 = Encoding.UTF8.GetBytes("rev3-second-edit");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\fallback.txt", v3, out _, 0, info));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\fallback.txt", info));
            ops.Cleanup("\\fallback.txt", info);
            ops.CloseFile("\\fallback.txt", info);

            Assert.Equal(2, fallbackBackend.PutExpectedEntries.Count);
            Assert.NotNull(fallbackBackend.PutExpectedEntries[0]);
            Assert.NotNull(fallbackBackend.PutExpectedEntries[1]);
            Assert.Equal(v2.Length, fallbackBackend.PutExpectedEntries[1]!.PlaintextSize);

            using var verify = new MemoryStream();
            await innerFallback.ReadFileAsync("fallback.txt", verify);
            Assert.Equal(v3, verify.ToArray());
        }
    }

    [Fact]
    public async Task A02_SetEndOfFile_mid_stream_extension_rejected_synchronously_without_discarding_written_data()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "MidStreamEof", cts.Token);

            const int chunkSize = 1024 * 1024;
            const int writtenLen = 17 * chunkSize;
            var chunk = new byte[chunkSize];
            Array.Fill(chunk, (byte)0x5A);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\extend-midstream.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            for (var i = 0; i < 17; i++)
                Assert.Equal(DokanResult.Success, ops.WriteFile("\\extend-midstream.bin", chunk, out _, (long)i * chunkSize, info));

            // Extending EOF beyond written high-water mark mid-stream must fail synchronously instead of silently discarding on Cleanup.
            Assert.Equal(DokanResult.NotImplemented, ops.SetEndOfFile("\\extend-midstream.bin", writtenLen + chunkSize, info));

            // Closing the handle commits the already-written 17 MiB intact.
            ops.Cleanup("\\extend-midstream.bin", info);
            ops.CloseFile("\\extend-midstream.bin", info);

            var entry = await backend.CurrentFileAsync("extend-midstream.bin");
            Assert.NotNull(entry);
            Assert.Equal(writtenLen, entry!.PlaintextSize);
        }
    }

    private sealed class BlockingUploadBackend(IVaultBackend inner) : IVaultBackend
    {
        public TaskCompletionSource PutEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenAsync(directory, cancellationToken);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken cancellationToken = default) => inner.ListChildrenNowAsync(directory, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, cancellationToken);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default) => inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, cancellationToken);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => inner.ReadFileAsync(vaultPath, destination, cancellationToken);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(vaultPath, offset, destination, cancellationToken);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => inner.PutFileAsync(vaultPath, plaintext, cancellationToken);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) => PutVersionAsync(vaultPath, plaintext, expected, null, cancellationToken);
        public async Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            PutEntered.TrySetResult();
            await ReleasePut.Task.ConfigureAwait(false);
        }
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, cancellationToken);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) => inner.ReplaceAsync(source, target, expectedVersion, cancellationToken);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.AddDirectoryAsync(vaultPath, cancellationToken);
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.DeleteEmptyDirectoryAsync(vaultPath, cancellationToken);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, cancellationToken);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => inner.MoveAsync(oldPath, newPath, cancellationToken);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => inner.CopyAsync(sourcePath, destinationPath, cancellationToken);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => inner.CurrentFileAsync(vaultPath, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task A04_Concurrent_DrainAndDisposeAsync_callers_share_single_drain_task()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new BlockingUploadBackend(inner);
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            var ops = new VaultDokanOperations(backend, "SharedDrain", cts.Token);

            const int chunkSize = 1024 * 1024;
            var chunk = new byte[chunkSize];
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\draining.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, info));
            Assert.Equal(DokanResult.Success, ops.SetAllocationSize("\\draining.bin", 17L * chunkSize, info));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\draining.bin", chunk, out _, 0, info));
            await backend.PutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var drain1 = ops.DrainAndDisposeAsync();
            var drain2 = ops.DrainAndDisposeAsync();
            Assert.Same(drain1, drain2);
            await Task.Delay(50);
            Assert.False(drain1.IsCompleted);
            Assert.False(drain2.IsCompleted);

            backend.ReleasePut.TrySetResult();
            await Task.WhenAll(drain1, drain2).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task A06_Zero_byte_file_reads_cleanly_and_supports_writable_open()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using (var empty = new MemoryStream())
                await backend.PutFileAsync("empty.txt", empty);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "ZeroByteTest", cts.Token);

            var okInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\empty.txt", DokanFileAccess.ReadData, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, okInfo));
            var buf = new byte[16];
            Assert.Equal(DokanResult.Success, ops.ReadFile("\\empty.txt", buf, out var readOk, 0, okInfo));
            Assert.Equal(0, readOk);
            ops.Cleanup("\\empty.txt", okInfo);
            ops.CloseFile("\\empty.txt", okInfo);

            var rwWriteInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\empty.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, rwWriteInfo));
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\empty.txt", new byte[] { 1, 2, 3 }, out var written, 0, rwWriteInfo));
            Assert.Equal(3, written);
            ops.Cleanup("\\empty.txt", rwWriteInfo);
            ops.CloseFile("\\empty.txt", rwWriteInfo);
        }
    }

    [Fact]
    public void A07_MemoryStream_wiping_zeros_full_backing_array_capacity_even_after_SetLength_zero()
    {
        var backing = new byte[4096];
        Array.Fill(backing, (byte)0xAB);
        var ms = new MemoryStream(backing, 0, backing.Length, writable: true, publiclyVisible: true);
        ms.Write(new byte[] { 1, 2, 3, 4 });

        // Shrinking via SetMemoryStreamLengthZeroingTail zeros the discarded tail immediately.
        VaultDokanOperations.SetMemoryStreamLengthZeroingTail(ms, 2);
        Assert.Equal(2, ms.Length);
        Assert.True(backing.AsSpan(2).ToArray().All(static b => b == 0));

        // Even when Length == 0, ZeroAndDisposeMemoryStream wipes the entire Capacity slice.
        Array.Fill(backing, (byte)0xCD);
        ms.SetLength(0);
        VaultDokanOperations.ZeroAndDisposeMemoryStream(ms);
        Assert.True(backing.All(static b => b == 0));
    }

    [Fact]
    public void A08_Dokan_DllImportResolver_ignores_non_dokan_libraries()
    {
        Assert.Equal(IntPtr.Zero, DokanUsbDriveProvider.ResolveDokanNativeLibrary("kernel32.dll", typeof(Dokan).Assembly, null));
        Assert.Equal(IntPtr.Zero, DokanUsbDriveProvider.ResolveDokanNativeLibrary("other.dll", typeof(Dokan).Assembly, null));
    }

    [Fact]
    public async Task B1_LocalVaultStorage_SetModifiedTime_uses_handle_and_detects_version_conflict()
    {
        var dir = Path.Combine(_root, "b1-local");
        Directory.CreateDirectory(dir);
        using var storage = new LocalVaultStorage(dir);
        var rel = "sample.bin";
        await File.WriteAllBytesAsync(Path.Combine(dir, rel), Encoding.UTF8.GetBytes("hello-b1"));
        var initial = storage.Find(rel);
        Assert.NotNull(initial);

        var targetUtc = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var applied = await storage.MutateAsync(
            StorageTarget.Of(rel, initial!),
            new StorageMutation.SetModifiedTime(targetUtc),
            CancellationToken.None);
        Assert.Equal(MutationOutcome.Applied, applied.Outcome);
        Assert.NotNull(applied.Entry);
        Assert.True(Math.Abs((applied.Entry!.ModifiedUtc - targetUtc).TotalSeconds) < 1.0);

        // Stale version must return Conflict without updating timestamp.
        var conflict = await storage.MutateAsync(
            StorageTarget.Of(rel, initial!) with { Version = "stale-version" },
            new StorageMutation.SetModifiedTime(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            CancellationToken.None);
        Assert.Equal(MutationOutcome.Conflict, conflict.Outcome);
    }

    private sealed class MinimalDummyBackend : IVaultBackend
    {
        public int DeleteCalls { get; private set; }
        public VaultIndex Index { get; } = new();
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VaultEntry>>([]);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default) { DeleteCalls++; return Task.CompletedTask; }
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default) => Task.FromResult<VaultEntry?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task B2_IVaultBackend_default_implementations_fail_safely()
    {
        var dummy = new MinimalDummyBackend();
        IVaultBackend iface = dummy;

        // Default DeleteEmptyDirectoryAsync returns false and NEVER calls recursive DeleteAsync.
        Assert.False(await iface.DeleteEmptyDirectoryAsync("folder"));
        Assert.Equal(0, dummy.DeleteCalls);

        // Default version-bound OpenReadAsync throws NotSupportedException when expectedVersion is non-null.
        await Assert.ThrowsAsync<NotSupportedException>(() => iface.OpenReadAsync("file.txt", 10, expectedVersion: "rev-1"));
    }

    [Fact]
    public void C1_and_C3_UsbTransitionOnly_and_TryResolveMountedUsbPlaces_work_as_specified()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounted = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            var vault = new VaultProfile
            {
                Id = "c1-v1",
                Name = "Vault",
                EncryptedFolder = "googledrive:c1-v1",
                DrivePath = "/My Drive/Vault",
                ExplorerSync = true,
                SyncFolder = @"C:\Vaults\C1",
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vault.Id] = 'Z' };

            var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault };
            Assert.True(TrayApplication.IsUsbTransitionOnly(vault, runningVirtualUsb: false, wanted));
            Assert.False(TrayApplication.IsUsbTransitionOnly(vault, runningVirtualUsb: true, wanted));
            Assert.False(TrayApplication.IsUsbTransitionOnly(vault, runningVirtualUsb: false, new Dictionary<string, VaultProfile> { [vault.Id] = vault with { Name = "Renamed" } }));

            var places = VaultExplorerWindow.TryResolveMountedUsbPlaces(vault, ["a.txt", "sub/b.pdf"]);
            Assert.NotNull(places);
            Assert.Equal([@"Z:\a.txt", @"Z:\sub\b.pdf"], places);
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbPlaces(vault, ["a.txt", "../escape.txt"]));
            Assert.Null(VaultExplorerWindow.TryResolveMountedUsbPlaces(vault, []));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounted;
        }
    }

    [Fact]
    [LegacyArchiveVerification(TestAntiPattern.AP1_SrcTextReadOutsideZ5, "Legacy src/docs text audit retained for backward coverage.")]
    public void C5_C8_Legal_Privacy_DiagUrl_and_SyncScript_hardening_invariants()
    {
        Assert.EndsWith("&diag=1", CryptDriveWindow.LocalizedContactUrlWithDiagnostic, StringComparison.Ordinal);

        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "CryptDrive.slnx"))) repo = repo.Parent;
        Assert.NotNull(repo);

        var license = File.ReadAllText(Path.Combine(repo!.FullName, "LICENSE.txt"));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(license, "DokanNet").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(license, "LTRData\\.Extensions").Count);
        Assert.Contains("軽過失に基づく損害賠償責任", license);
        Assert.Contains("SLIGHT NEGLIGENCE", license);

        var notices = File.ReadAllText(Path.Combine(repo.FullName, "THIRD-PARTY-NOTICES.txt"));
        Assert.Contains("LGPL / MIT", notices);
        Assert.DoesNotContain("LGPL-2.1 / MIT", notices);

        var documentsCs = File.ReadAllText(Path.Combine(repo.FullName, "src", "CryptDrive", "Upload", "CryptDriveWindow.Documents.cs"));
        Assert.Contains("LGPL / MIT", documentsCs);
        Assert.DoesNotContain("LGPL-2.1 / MIT", documentsCs);

        var privacy = File.ReadAllText(Path.Combine(repo.FullName, "docs", "privacy.html"));
        Assert.True(System.Text.RegularExpressions.Regex.Matches(privacy, "CurrentSession").Count >= 1);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(privacy, "Limited Use").Count >= 1);
        Assert.True(System.Text.RegularExpressions.Regex.Matches(privacy, "https://developers\\.google\\.com/terms/api-services-user-data-policy").Count >= 1);
        Assert.DoesNotContain("他のセッション／管理者アプリからのアクセスを許可", privacy);

        var specsDir = Path.Combine(repo.FullName, "specs");
        if (Directory.Exists(specsDir))
        {
            var backendSpecPath = Path.Combine(specsDir, "CRYPTDRIVE-BACKEND-SPEC.md");
            Assert.True(File.Exists(backendSpecPath));
            var backendSpec = File.ReadAllText(backendSpecPath);
            Assert.Contains("LGPL / MIT", backendSpec);
            Assert.DoesNotContain("LGPL-2.1 / MIT", backendSpec);

            var syncScriptPath = Path.Combine(specsDir, "tools", "Sync-PublicRepository.ps1");
            Assert.True(File.Exists(syncScriptPath));
            var syncScript = File.ReadAllText(syncScriptPath);
            Assert.Contains("binlog|dmp", syncScript);
            Assert.Contains("GetFolderPath('UserProfile')", syncScript);
            Assert.Contains("/(?:mnt/)?[A-Za-z]", syncScript);
        }

        var userProfileRegex = new System.Text.RegularExpressions.Regex(
            @"(?i)(?:[A-Za-z]:|/(?:mnt/)?[A-Za-z])(?:\\|/)+Users(?:\\|/)+testuser(?:\\|/)");
        Assert.Matches(userProfileRegex, @"C:\Users\testuser\secret.txt");
        Assert.Matches(userProfileRegex, @"C:\\Users\\testuser\\secret.txt");
        Assert.Matches(userProfileRegex, "C:/Users/testuser/secret.txt");
        Assert.Matches(userProfileRegex, "/c/Users/testuser/secret.txt");
        Assert.Matches(userProfileRegex, "/mnt/c/Users/testuser/secret.txt");
        Assert.DoesNotMatch(userProfileRegex, "Users/testuser/secret.txt");
    }

    // ---------------------------------------------------------------- Round-2 Convergence Regression Tests (A-03, D-1..D-5)

    [Fact]
    public async Task Round2_A03_Unconfirmed_bridge_teardown_retries_actionably_disposes_backend_and_allows_replacement()
    {
        var vault = new VaultProfile
        {
            Id = "r2-a03",
            Name = "RetryVault",
            EncryptedFolder = "googledrive:r2-a03",
            DrivePath = "/My Drive/RetryVault",
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "r2-a03-sync"),
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        var stopAttempts = 0;
        var backendDisposed = false;
        Func<Task> retryTeardown = () =>
        {
            var attempt = Interlocked.Increment(ref stopAttempts);
            if (attempt < 2)
                throw new BridgeTeardownException("Transient unmount failure.");
            backendDisposed = true;
            return Task.CompletedTask;
        };

        var stopCts = new CancellationTokenSource();
        var faultedTask = Task.Run(async () =>
        {
            try { await Task.Delay(Timeout.Infinite, stopCts.Token); }
            catch (OperationCanceledException) { }
            try { await retryTeardown(); }
            catch (BridgeTeardownException bte)
            {
                throw new BridgeTeardownException(bte.Message, bte, retryTeardown);
            }
        });

        var running = new TrayApplication.Bridge(vault, virtualUsb: true, stopCts, faultedTask);
        var bridges = new Dictionary<string, TrayApplication.Bridge> { [vault.Id] = running };
        var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault with { UsbDriveMount = false } };

        // Attempt 1: teardown fails transiently -> blocks replacement, keeps running in bridges and backend alive.
        var unsettled1 = await TrayApplication.StopBridgesAsync([running], bridges, wanted, _ => { }, _ => Task.CompletedTask);
        Assert.Single(unsettled1);
        Assert.IsType<BridgeTeardownException>(unsettled1[0]);
        Assert.True(bridges.ContainsKey(vault.Id));
        Assert.NotNull(running.RetryTeardown);
        Assert.Equal(1, stopAttempts);
        Assert.False(backendDisposed);

        // Attempt 2: retries via RetryTeardown (not dead running.Task) -> disposes backend, removes bridge, allows replacement.
        var unsettled2 = await TrayApplication.StopBridgesAsync([running], bridges, wanted, _ => { }, _ => Task.CompletedTask);
        Assert.Empty(unsettled2);
        Assert.False(bridges.ContainsKey(vault.Id));
        Assert.Null(running.RetryTeardown);
        Assert.Equal(2, stopAttempts);
        Assert.True(backendDisposed);
    }

    [Fact]
    [LegacyArchiveVerification(TestAntiPattern.AP1_SrcTextReadOutsideZ5, "Legacy Program.cs text check paired with behavioral bridge transition assertions.")]
    public async Task Round2_D1_D5_Deferred_usb_bridge_auto_transitions_after_unsent_files_clear_with_single_authority()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "CryptDrive.slnx"))) repo = repo.Parent;
        Assert.NotNull(repo);
        var programCs = File.ReadAllText(Path.Combine(repo!.FullName, "src", "CryptDrive", "Program.cs"));
        var bridgeIdx = programCs.IndexOf("static async Task RunVaultBridgeAsync", StringComparison.Ordinal);
        Assert.True(bridgeIdx >= 0);
        var bridgeBody = programCs[bridgeIdx..programCs.IndexOf("static CryptDrive.Google.GoogleAccountSession? AccountSession", bridgeIdx, StringComparison.Ordinal)];
        Assert.DoesNotContain("HasUnsentFiles", bridgeBody);

        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        try
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "d1-sync")).FullName;
            var unsentFile = Path.Combine(syncRoot, "unsent.txt");
            await File.WriteAllTextAsync(unsentFile, "waiting-for-upload");

            var vault = new VaultProfile
            {
                Id = "r2-d1",
                Name = "DeferredVault",
                EncryptedFolder = "googledrive:r2-d1",
                DrivePath = "/My Drive/DeferredVault",
                ExplorerSync = true,
                SyncFolder = syncRoot,
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };
            var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault };
            var bridges = new Dictionary<string, TrayApplication.Bridge>
            {
                [vault.Id] = new TrayApplication.Bridge(vault, virtualUsb: false, new CancellationTokenSource(), Task.CompletedTask)
            };

            var transitioned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hideCalls = 0;
            var reconcileCalls = 0;
            using var stopCts = new CancellationTokenSource();
            TrayApplication.DeferredUsbRetryScheduler? scheduler = null;

            async Task ReconcileAsync()
            {
                Interlocked.Increment(ref reconcileCalls);
                var stopping = bridges.Values.Where(b => TrayApplication.ShouldStopBridge(b.Vault, b.VirtualUsb, wanted)).ToList();
                stopping.RemoveAll(b => TrayApplication.IsUsbTransitionOnly(b.Vault, b.VirtualUsb, wanted)
                    && Directory.Exists(b.Vault.SyncFolder)
                    && CloudFilesProvider.HasUnsentFiles(b.Vault.SyncFolder, [], b.Vault.Id));
                await TrayApplication.StopBridgesAsync(stopping, bridges, wanted, _ => { }, _ =>
                {
                    Interlocked.Increment(ref hideCalls);
                    return Task.CompletedTask;
                });
                if (!bridges.ContainsKey(vault.Id))
                {
                    bridges[vault.Id] = new TrayApplication.Bridge(vault, virtualUsb: true, new CancellationTokenSource(), Task.CompletedTask);
                    transitioned.TrySetResult();
                }
                scheduler!.ScheduleIfNeeded();
            }

            scheduler = new TrayApplication.DeferredUsbRetryScheduler(
                () => TimeSpan.FromMilliseconds(25),
                () => TrayApplication.HasDeferredVirtualUsbBridge(bridges.Values),
                ReconcileAsync,
                stopCts.Token);

            // Initial reconcile sees unsent file -> stays deferred in Explorer Sync mode and schedules retry.
            await ReconcileAsync();
            Assert.False(bridges[vault.Id].VirtualUsb);
            Assert.True(TrayApplication.HasDeferredVirtualUsbBridge(bridges.Values));
            Assert.Equal(0, hideCalls);

            // Clear unsent file (simulating CloudFilesProvider upload completion) -> scheduler auto-transitions to VirtualUsb.
            File.Delete(unsentFile);
            await transitioned.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(bridges[vault.Id].VirtualUsb);
            Assert.False(TrayApplication.HasDeferredVirtualUsbBridge(bridges.Values));
            Assert.Equal(1, hideCalls);

            // Once transitioned, scheduler stops firing further retries.
            var countAfter = Volatile.Read(ref reconcileCalls);
            await Task.Delay(120);
            Assert.Equal(countAfter, Volatile.Read(ref reconcileCalls));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
        }
    }

    [Fact]
    public async Task Round2_D2_Vault_card_and_OpenInWindowsExplorer_stay_live_during_virtual_usb_deferral()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "d2-sync")).FullName;
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "d2-vault")).FullName;
        var location = VaultStorage.GoogleDrivePrefix + "d2-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(location, vaultDir));

        var vault = new VaultProfile
        {
            Id = "r2-d2",
            Name = "DeferCardVault",
            EncryptedFolder = location,
            DrivePath = "/My Drive/DeferCardVault",
            ExplorerSync = true,
            SyncFolder = syncRoot,
            UsbDriveMount = true,
            UsbDriveLetter = "Z",
            AccountEmail = "defer@example.com"
        };

        var settingsPath = Path.Combine(_root, "d2-settings.json");
        var prevSettings = AppSettings.PathForTesting.Value;
        var prevSignedIn = Google.GoogleAccount.SignedInForTesting.Value;
        var prevClient = Google.GoogleAuth.ClientFileForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings { Vaults = [vault] }.Save();
        Google.GoogleAccount.SignedInForTesting.Value = "defer@example.com";
        Google.GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "no-d2-client.json");
        StoreLicense.LicensedForTesting.Value = true;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>();
        NativeUnlock.Connect(vault);

        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = vault.Id,
                BaselineFile = Path.Combine(_root, "d2.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };

            try
            {
                // During deferral (UsesVirtualUsb == true, usbLetter == null, Explorer provider connected):
                Assert.False(VaultExplorerWindow.UsesVirtualUsbForOpen(vault, hasExplorerProvider: true));
                // Once Explorer provider disconnects (or USB letter mounts):
                Assert.True(VaultExplorerWindow.UsesVirtualUsbForOpen(vault, hasExplorerProvider: false));

                OnSta(() =>
                {
                    Loc.SetForTesting(Loc.Source);
                    var window = new CryptDriveWindow(id => id == vault.Id ? provider : null, () => [provider]) { ThemeMode = ThemeMode.Light };
                    try
                    {
                        Assert.False(window.EffectivelyUsesVirtualUsb(vault));
                        Assert.True(window.EffectivelyUsesVirtualUsb(vault, 'Z'));

                        // Vault card renders live Explorer Sync state & keeps both open buttons enabled (not stuck on "接続しています…").
                        var page = window.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                        var pageText = CollectText(page);
                        Assert.Contains("接続中（エクスプローラー統合：「DeferCardVault」）", pageText);
                        Assert.DoesNotContain("Google ドライブに接続しています…", pageText);
                        static IEnumerable<Button> CollectButtons(DependencyObject root)
                        {
                            if (root is Button btn) yield return btn;
                            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                                foreach (var nested in CollectButtons(child)) yield return nested;
                        }
                        var buttons = CollectButtons(page).ToList();
                        var openCryptDrive = buttons.Single(b => CollectText(b).Contains("PlainDriveで開く"));
                        var openExplorer = buttons.Single(b => CollectText(b).Contains("エクスプローラーで開く"));
                        Assert.True(openCryptDrive.IsEnabled);
                        Assert.True(openExplorer.IsEnabled);

                        var settingsWin = window.BuildVaultSettingsWindow(vault.Id);
                        Assert.NotNull(settingsWin);
                        var syncFolderText = FindByAutomationId<TextBlock>(settingsWin!, "VaultInfoSyncFolder");
                        Assert.NotNull(syncFolderText);
                        Assert.Equal(syncRoot, syncFolderText!.Text);
                        settingsWin.Close();
                    }
                    finally
                    {
                        window.AllowClose = true;
                        window.Close();
                    }
                });
            }
            finally
            {
                NativeUnlock.Forget(vault);
                AppSettings.PathForTesting.Value = prevSettings;
                Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
                Google.GoogleAuth.ClientFileForTesting.Value = prevClient;
                StoreLicense.LicensedForTesting.Value = prevLicensed;
                DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
                DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
            }
        }
    }

    [Fact]
    public async Task Round2_D3_Turning_UsbDriveMount_off_is_not_blocked_by_CloudFilesProvider_IsTransferring()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "d3-sync")).FullName;
        var lockedDoc = Path.Combine(syncRoot, "locked-retry.docx");
        await File.WriteAllTextAsync(lockedDoc, "locked-content");

        var vault = new VaultProfile
        {
            Id = "r2-d3",
            Name = "OffNotBlockedVault",
            EncryptedFolder = "googledrive:r2-d3",
            DrivePath = "/My Drive/OffNotBlockedVault",
            ExplorerSync = true,
            SyncFolder = syncRoot,
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        var settingsPath = Path.Combine(_root, "d3-settings.json");
        var prevSettings = AppSettings.PathForTesting.Value;
        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings { Vaults = [vault] }.Save();

        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = vault.Id,
                BaselineFile = Path.Combine(_root, "d3.sync"),
                SyncStateFlushDelay = TimeSpan.Zero
            };
            try
            {
                using (new FileStream(lockedDoc, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.Read))
                {
                    await provider.UploadWhenReadyAsync(lockedDoc);
                    Assert.True(provider.IsTransferring);

                    OnSta(() =>
                    {
                        Loc.SetForTesting(Loc.Source);
                        var window = new CryptDriveWindow(id => id == vault.Id ? provider : null, () => [provider]) { AllowClose = true };
                        try
                        {
                            // Default check (remove/rename/USB-ON) still blocks while Explorer provider has retries.
                            var fullTask = window.TransferBlockAsync(vault, checkUnsentSyncFolder: true);
                            WaitForDispatcherCondition(() => fullTask.IsCompleted, TimeSpan.FromSeconds(5));
                            Assert.NotNull(fullTask.GetAwaiter().GetResult());

                            // Turning UsbDriveMount OFF (checkUnsentSyncFolder: false) is NEVER blocked by CloudFilesProvider.IsTransferring.
                            var offTask = window.TransferBlockAsync(vault, checkUnsentSyncFolder: false);
                            WaitForDispatcherCondition(() => offTask.IsCompleted, TimeSpan.FromSeconds(5));
                            Assert.Null(offTask.GetAwaiter().GetResult());
                        }
                        finally
                        {
                            window.Close();
                        }
                    });
                }
            }
            finally
            {
                AppSettings.PathForTesting.Value = prevSettings;
            }
        }
    }

    [Fact]
    public void Round2_D4_Usb_drag_out_sets_CF_HDROP_without_synchronous_ShellIdList()
    {
        OnSta(() =>
        {
            var data = new DataObject();
            string[] usbPlaces = [@"Z:\docs\alpha.txt", @"Z:\docs\beta.pdf"];
            VaultExplorerWindow.AddDragExplorerPlaces(data, usbPlaces, isVirtualUsb: true);

            Assert.True(data.GetDataPresent(DataFormats.FileDrop));
            var dropList = data.GetFileDropList();
            Assert.Equal(2, dropList.Count);
            Assert.Equal(@"Z:\docs\alpha.txt", dropList[0]);
            Assert.Equal(@"Z:\docs\beta.pdf", dropList[1]);
            Assert.False(data.GetDataPresent("Shell IDList Array"));
        });
    }

    // ---------------------------------------------------------------- Round-3 Convergence Regression Tests (Fixes 1..7)

    [Fact]
    public async Task Round3_Fix1_OutOfOrder_PreSized_Ram_Coalesces_And_MoveFileReplace_Allows_Small_ZeroExtension()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new FailOncePutBackend(inner) { FailCount = 0 };
        await using (backend)
        {
            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "Round3Fix1", cts.Token);

            // Scenario 1 (Astra R3-H1): SetEndOfFile(8 MiB) -> write [4..8 MiB) -> FlushFileBuffers does NOT commit partial ->
            // write [0..4 MiB) -> FlushFileBuffers commits full 8 MiB durably and propagates backend errors.
            const int halfLen = 4 * 1024 * 1024;
            const int fullLen = 8 * 1024 * 1024;
            var firstHalf = new byte[halfLen];
            var secondHalf = new byte[halfLen];
            RandomNumberGenerator.Fill(firstHalf);
            RandomNumberGenerator.Fill(secondHalf);

            var oooInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\ooo-8m.bin", DokanFileAccess.GenericWrite, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, oooInfo));
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\ooo-8m.bin", fullLen, oooInfo));

            // Use PagingIo = true so WriteFile itself does not eager-commit, exercising FlushFileBuffers directly.
            oooInfo.PagingIo = true;
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ooo-8m.bin", secondHalf, out var written2, halfLen, oooInfo));
            Assert.Equal(halfLen, written2);
            oooInfo.PagingIo = false;

            // Only [4..8 MiB) written so far: FlushFileBuffers must NOT commit partial zero-filled [0..4 MiB).
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ooo-8m.bin", oooInfo));
            Assert.Null(await inner.CurrentFileAsync("ooo-8m.bin"));

            oooInfo.PagingIo = true;
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\ooo-8m.bin", firstHalf, out var written1, 0, oooInfo));
            Assert.Equal(halfLen, written1);
            oooInfo.PagingIo = false;

            // [0..4 MiB) coalesced with [4..8 MiB) -> [0..8 MiB): FlushFileBuffers must commit and propagate transient error.
            backend.FailCount = 1;
            Assert.NotEqual(DokanResult.Success, ops.FlushFileBuffers("\\ooo-8m.bin", oooInfo));
            Assert.Null(await inner.CurrentFileAsync("ooo-8m.bin"));

            // Retry FlushFileBuffers succeeds durably before Cleanup.
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\ooo-8m.bin", oooInfo));
            var committed = await inner.CurrentFileAsync("ooo-8m.bin");
            Assert.NotNull(committed);
            Assert.Equal(fullLen, committed!.PlaintextSize);

            ops.Cleanup("\\ooo-8m.bin", oooInfo);
            ops.CloseFile("\\ooo-8m.bin", oooInfo);

            using (var ms = new MemoryStream())
            {
                await inner.ReadFileAsync("ooo-8m.bin", ms);
                var actual = ms.ToArray();
                Assert.Equal(fullLen, actual.Length);
                Assert.True(actual.AsSpan(0, halfLen).SequenceEqual(firstHalf));
                Assert.True(actual.AsSpan(halfLen, halfLen).SequenceEqual(secondHalf));
            }

            // Scenario 2 (Opus L-2): intentional <= 16 MiB zero-extension followed by MoveFile(replace: true) succeeds.
            using (var oldSeed = new MemoryStream(Encoding.UTF8.GetBytes("old-target")))
                await inner.PutFileAsync("target.bin", oldSeed);

            var tmpInfo = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\tmp.bin", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.None, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, tmpInfo));
            var header = new byte[100];
            RandomNumberGenerator.Fill(header);
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\tmp.bin", header, out var headerWritten, 0, tmpInfo));
            Assert.Equal(100, headerWritten);
            Assert.Equal(DokanResult.Success, ops.SetEndOfFile("\\tmp.bin", 4096, tmpInfo));

            Assert.Equal(DokanResult.Success, ops.MoveFile("\\tmp.bin", "\\target.bin", replace: true, tmpInfo));
            ops.Cleanup("\\target.bin", tmpInfo);
            ops.CloseFile("\\target.bin", tmpInfo);

            using (var ms = new MemoryStream())
            {
                await inner.ReadFileAsync("target.bin", ms);
                var replaced = ms.ToArray();
                Assert.Equal(4096, replaced.Length);
                Assert.True(replaced.AsSpan(0, 100).SequenceEqual(header));
                Assert.True(replaced.AsSpan(100).IndexOfAnyExcept((byte)0) < 0);
            }
        }
    }

    [Fact]
    public async Task Round3_Fix2_Fallback_Never_Passes_CreateOnly_And_Recovers_Revision_On_Next_Commit()
    {
        var (inner, _) = CreateTestBackend();
        var backend = new NullCurrentFileAfterPutBackend(inner);
        await using (backend)
        {
            using (var seed = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
                await inner.PutFileAsync("SubDir/item.txt", seed);

            using var cts = new CancellationTokenSource();
            using var ops = new VaultDokanOperations(backend, "Round3Fix2", cts.Token);

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile("\\subdir\\item.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.None, FileMode.Open, FileOptions.None, FileAttributes.Normal, info));

            // Suppress Index + CurrentFileAsync + ListChildrenNowAsync during commit 1 to force RecordCommittedFallback.
            backend.ReturnNullCurrentFile = true;
            backend.ReturnEmptyChildren = true;
            var v2 = Encoding.UTF8.GetBytes("v2-fallback");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\subdir\\item.txt", v2, out _, 0, info));
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\subdir\\item.txt", info));

            // While metadata remains completely unavailable, commit 2 must NOT call PutVersionAsync with expected: null (createOnly);
            // it must fail cleanly with SharingViolation (StorageFileChangedException).
            var v3 = Encoding.UTF8.GetBytes("v3-recovered");
            Assert.Equal(DokanResult.Success, ops.WriteFile("\\subdir\\item.txt", v3, out _, 0, info));
            var countBefore = backend.PutExpectedEntries.Count;
            Assert.Equal(DokanResult.SharingViolation, ops.FlushFileBuffers("\\subdir\\item.txt", info));
            Assert.Equal(countBefore, backend.PutExpectedEntries.Count);

            // Once ListChildrenNowAsync works again, WriteSession recovers the real VaultEntry and commits with confirmed revision binding.
            backend.ReturnEmptyChildren = false;
            Assert.Equal(DokanResult.Success, ops.FlushFileBuffers("\\subdir\\item.txt", info));
            Assert.Equal(countBefore + 1, backend.PutExpectedEntries.Count);
            Assert.NotNull(backend.PutExpectedEntries[^1]);
            Assert.Equal(v2.Length, backend.PutExpectedEntries[^1]!.PlaintextSize);

            ops.Cleanup("\\subdir\\item.txt", info);
            ops.CloseFile("\\subdir\\item.txt", info);

            using var ms = new MemoryStream();
            await inner.ReadFileAsync("SubDir/item.txt", ms);
            Assert.Equal(v3, ms.ToArray());
        }
    }

    [Fact]
    public async Task Round3_Fix3_Retained_Failed_Teardown_Bridge_Is_Always_Reconciled_Even_When_Settings_Match()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        try
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            var vault = new VaultProfile
            {
                Id = "r3-fix3",
                Name = "RetainedBridgeVault",
                EncryptedFolder = "googledrive:r3-fix3",
                DrivePath = "/My Drive/RetainedBridgeVault",
                ExplorerSync = true,
                SyncFolder = Path.Combine(_root, "r3-fix3-sync"),
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };

            var retryCalled = false;
            using var stopCts = new CancellationTokenSource();
            var running = new TrayApplication.Bridge(vault, virtualUsb: true, stopCts, Task.CompletedTask)
            {
                RetryTeardown = () =>
                {
                    retryCalled = true;
                    return Task.CompletedTask;
                }
            };

            // wanted matches running.Vault and running.VirtualUsb identically, yet RetryTeardown is pending.
            var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault };
            Assert.False(TrayApplication.ShouldStopBridge(running.Vault, running.VirtualUsb, wanted));
            Assert.True(TrayApplication.ShouldStopBridge(running, wanted));

            // Also holds when Stop was already cancelled (even without RetryTeardown yet).
            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            var canceledBridge = new TrayApplication.Bridge(vault, virtualUsb: true, canceledCts, Task.CompletedTask);
            Assert.True(TrayApplication.ShouldStopBridge(canceledBridge, wanted));

            var bridges = new Dictionary<string, TrayApplication.Bridge> { [vault.Id] = running };
            var stopping = bridges.Values.Where(b => TrayApplication.ShouldStopBridge(b, wanted)).ToList();
            Assert.Single(stopping);

            var unsettled = await TrayApplication.StopBridgesAsync(stopping, bridges, wanted, _ => { }, _ => Task.CompletedTask);
            Assert.Empty(unsettled);
            Assert.True(retryCalled);
            Assert.False(bridges.ContainsKey(vault.Id));
            Assert.Null(running.RetryTeardown);
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
        }
    }

    [Fact]
    public async Task Round3_Fix4_CloudFilesProvider_StopBridgeAsync_Retries_Disconnect_While_Connected()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "r3-fix4-sync")).FullName;
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            var disconnectCalls = 0;
            var failDisconnect = true;
            using var provider = new CloudFilesProvider(syncRoot, backend)
            {
                VaultId = "r3-fix4",
                BaselineFile = Path.Combine(_root, "r3-fix4.sync"),
                SyncStateFlushDelay = TimeSpan.Zero,
                KeptNoteDeadline = TimeSpan.FromSeconds(1),
                DisconnectRetryDelay = TimeSpan.Zero,
                DisconnectSyncRootForTesting = () =>
                {
                    Interlocked.Increment(ref disconnectCalls);
                    return failDisconnect ? unchecked((int)0x80070020) : 0;
                }
            };
            provider.Connected = true;

            // 1st StopBridgeAsync: all 60 disconnect attempts fail -> throws BridgeTeardownException and IsConnected remains true.
            await Assert.ThrowsAsync<BridgeTeardownException>(() => provider.StopBridgeAsync());
            Assert.True(provider.IsConnected);
            Assert.Equal(60, Volatile.Read(ref disconnectCalls));

            // 2nd StopBridgeAsync (RetryTeardown): must genuinely invoke disconnect again (not early-return on _disposed == 1).
            failDisconnect = false;
            await provider.StopBridgeAsync();
            Assert.False(provider.IsConnected);
            Assert.Equal(61, Volatile.Read(ref disconnectCalls));

            // 3rd StopBridgeAsync after confirmed disconnect is an idempotent no-op.
            await provider.StopBridgeAsync();
            Assert.Equal(61, Volatile.Read(ref disconnectCalls));
        }
    }

    [Fact]
    public async Task Round3_Fix5_ShouldDeferVirtualUsbTransitionAsync_Defers_While_Synced_File_Is_Open()
    {
        var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "r3-fix5-sync")).FullName;
        var syncedFile = Path.Combine(syncRoot, "synced.docx");
        await File.WriteAllTextAsync(syncedFile, "already-synced-content");

        var vault = new VaultProfile
        {
            Id = "r3-fix5",
            Name = "OpenFileDeferVault",
            EncryptedFolder = "googledrive:r3-fix5",
            DrivePath = "/My Drive/OpenFileDeferVault",
            ExplorerSync = true,
            SyncFolder = syncRoot,
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        try
        {
            // Mark synced.docx as kept-in-sync so HasUnsentFiles returns false and ONLY the open handle triggers deferral.
            LockedExplorerFolder.RecordKeptInSync(syncRoot, vault.Name, isInSync: _ => true, attributesOf: _ => FileAttributes.ReparsePoint, vaultId: vault.Id);
            Assert.False(CloudFilesProvider.HasUnsentFiles(syncRoot, [], vault.Id));
            Assert.False(await TrayApplication.ShouldDeferVirtualUsbTransitionAsync(vault, activeProvider: null));

            // Hold synced.docx open for writing -> must defer transition.
            using (new FileStream(syncedFile, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.Read))
            {
                Assert.False(CloudFilesProvider.HasUnsentFiles(syncRoot, [], vault.Id));
                Assert.True(await TrayApplication.ShouldDeferVirtualUsbTransitionAsync(vault, activeProvider: null));
            }

            // Once closed -> deferral clears immediately.
            Assert.False(await TrayApplication.ShouldDeferVirtualUsbTransitionAsync(vault, activeProvider: null));
        }
        finally
        {
            LockedExplorerFolder.ForgetKeptInSync(syncRoot);
        }
    }

    [Fact]
    public void Round3_Fix7_RealPath_And_ExplorerFolderOf_Resolve_SyncFolder_During_Deferred_Explorer_Sync()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounted = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            var syncRoot = Directory.CreateDirectory(Path.Combine(_root, "r3-fix7-sync")).FullName;
            var subDir = Directory.CreateDirectory(Path.Combine(syncRoot, "docs")).FullName;
            var vault = new VaultProfile
            {
                Id = "r3-fix7",
                Name = "DeferredPathVault",
                EncryptedFolder = "googledrive:r3-fix7",
                DrivePath = "/My Drive/DeferredPathVault",
                ExplorerSync = true,
                SyncFolder = syncRoot,
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };

            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>();

            // Deferred Explorer Sync active (MountedLetterFor == null, hasActiveExplorerProvider == true):
            Assert.False(TrayApplication.EffectivelyUsesVirtualUsb(vault, hasActiveExplorerProvider: true));
            Assert.Equal(Path.Combine(syncRoot, "docs", "note.txt"), VaultExplorerWindow.RealPath(vault, "docs/note.txt", hasActiveExplorerProvider: true));
            var matched = VaultCatalog.ExplorerFolderOf([vault], Path.Combine(subDir, "note.txt"), id => id == vault.Id);
            Assert.NotNull(matched);
            Assert.Equal(vault.Id, matched!.Value.Vault.Id);
            Assert.Equal("docs/note.txt", matched.Value.Destination);

            var resolvedTyped = VaultExplorerWindow.ResolveTypedPath([vault], subDir, "", id => id == vault.Id);
            Assert.Equal(new ExplorerLocation(vault.Id, "docs"), resolvedTyped);

            var uploadJob = new TransferJob("upload", "docs", (_, _) => Task.CompletedTask, vaultId: vault.Id);
            var target = CryptDriveWindow.ExplorerTargetOf(uploadJob, [vault], id => id == vault.Id);
            Assert.Equal(new ExplorerTarget(syncRoot, "docs", false), target);

            // Once Explorer provider is gone (not deferred, waiting for USB mount):
            Assert.True(TrayApplication.EffectivelyUsesVirtualUsb(vault, hasActiveExplorerProvider: false));
            Assert.Equal(@"DeferredPathVault\docs\note.txt", VaultExplorerWindow.RealPath(vault, "docs/note.txt", hasActiveExplorerProvider: false));
            Assert.Null(VaultCatalog.ExplorerFolderOf([vault], Path.Combine(subDir, "note.txt"), _ => false));
            Assert.Null(CryptDriveWindow.ExplorerTargetOf(uploadJob, [vault], _ => false));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounted;
        }
    }

    // ---------------------------------------------------------------- Round-4 Convergence Regression Tests (Fixes 1..2)

    [Fact]
    public async Task Round4_Fix1_CloudFilesProvider_StopBridgeAsync_Treats_Permanent_32Bit_HResult_As_Disconnected_Immediately()
    {
        var (backend, _) = CreateTestBackend();
        await using (backend)
        {
            uint[] permanentHResults = [0x80070006u, 0x80070490u, 0x80070186u];
            foreach (var hr in permanentHResults)
            {
                var syncRoot = Directory.CreateDirectory(Path.Combine(_root, $"r4-fix1-{hr:x8}")).FullName;
                var attempts = 0;
                using var provider = new CloudFilesProvider(syncRoot, backend)
                {
                    VaultId = $"r4-fix1-{hr:x8}",
                    BaselineFile = Path.Combine(_root, $"r4-fix1-{hr:x8}.sync"),
                    SyncStateFlushDelay = TimeSpan.Zero,
                    KeptNoteDeadline = TimeSpan.FromSeconds(1),
                    DisconnectRetryDelay = TimeSpan.Zero,
                    DisconnectSyncRootForTesting = () =>
                    {
                        Interlocked.Increment(ref attempts);
                        return unchecked((int)hr);
                    }
                };
                provider.Connected = true;

                await provider.StopBridgeAsync();
                Assert.Equal(1, Volatile.Read(ref attempts));
                Assert.False(provider.IsConnected);
            }
        }
    }

    [Fact]
    public async Task Round4_Fix2_SelfFaulted_Bridge_With_Uncancelled_Token_And_Null_RetryTeardown_Is_Selected_And_Settled()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        try
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            var vault = new VaultProfile
            {
                Id = "r4-fix2",
                Name = "SelfFaultedBridgeVault",
                EncryptedFolder = "googledrive:r4-fix2",
                DrivePath = "/My Drive/SelfFaultedBridgeVault",
                ExplorerSync = true,
                SyncFolder = Path.Combine(_root, "r4-fix2-sync"),
                UsbDriveMount = true,
                UsbDriveLetter = "Z"
            };

            var retryCalls = 0;
            Func<Task> retryDelegate = () =>
            {
                Interlocked.Increment(ref retryCalls);
                return Task.CompletedTask;
            };

            using var stopCts = new CancellationTokenSource();
            var faultedTask = Task.FromException(new BridgeTeardownException("fault", new IOException("busy"), retryDelegate));
            var bridge = new TrayApplication.Bridge(vault, virtualUsb: true, stopCts, faultedTask);
            var wanted = new Dictionary<string, VaultProfile> { [vault.Id] = vault };

            Assert.Null(bridge.RetryTeardown);
            Assert.False(bridge.Stop.IsCancellationRequested);
            Assert.False(TrayApplication.ShouldStopBridge(bridge.Vault, bridge.VirtualUsb, wanted));
            Assert.True(TrayApplication.ShouldStopBridge(bridge, wanted));
            Assert.True(TrayApplication.HasDeferredVirtualUsbBridge([bridge]));
            Assert.Same(retryDelegate, TrayApplication.ExtractFaultedRetryTeardown(bridge.Task));

            var bridges = new Dictionary<string, TrayApplication.Bridge> { [vault.Id] = bridge };
            var stopping = bridges.Values.Where(b => TrayApplication.ShouldStopBridge(b, wanted)).ToList();
            Assert.Single(stopping);

            var unsettled = await TrayApplication.StopBridgesAsync(stopping, bridges, wanted, _ => { }, _ => Task.CompletedTask);
            Assert.Empty(unsettled);
            Assert.Equal(1, Volatile.Read(ref retryCalls));
            Assert.False(bridges.ContainsKey(vault.Id));
            Assert.Null(bridge.RetryTeardown);
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
        }
    }

    // ---------------------------------------------------------------- Round-5 Convergence Regression Tests (Fix 1)

    [Fact]
    public async Task Round5_Fix1_Overlapping_Settle_And_Shutdown_Share_Single_InFlight_Retry_Task_And_Permit_Retry_After_Failure()
    {
        var vault = new VaultProfile
        {
            Id = "r5-fix1",
            Name = "SharedRetryVault",
            EncryptedFolder = "googledrive:r5-fix1",
            DrivePath = "/My Drive/SharedRetryVault",
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "r5-fix1-sync"),
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        // 1. Overlapping SettleStoppingBridgeAsync and shutdown GetOrStartRetryAsync share one in-flight retry task (invocations == 1).
        var invocations = 0;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> gatedRetry = async () =>
        {
            Interlocked.Increment(ref invocations);
            entered.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
        };

        using var stopCts1 = new CancellationTokenSource();
        var faultedTask1 = Task.FromException(new BridgeTeardownException("fault", new IOException("busy"), gatedRetry));
        var bridge1 = new TrayApplication.Bridge(vault, virtualUsb: true, stopCts1, faultedTask1);
        bridge1.AdoptRetryIfMissing(TrayApplication.ExtractFaultedRetryTeardown(bridge1.Task));

        var settleTask = TrayApplication.SettleStoppingBridgeAsync(bridge1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var concurrentShutdownTask = bridge1.GetOrStartRetryAsync();
        Assert.NotNull(concurrentShutdownTask);
        Assert.False(concurrentShutdownTask!.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref invocations));

        release.TrySetResult(true);
        Assert.Null(await settleTask.WaitAsync(TimeSpan.FromSeconds(5)));
        await concurrentShutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref invocations));
        Assert.Null(bridge1.RetryTeardown);

        // Post-settlement AdoptRetryIfMissing + GetOrStartRetryAsync must not re-invoke the already-settled retry.
        bridge1.AdoptRetryIfMissing(TrayApplication.ExtractFaultedRetryTeardown(bridge1.Task));
        var postSettledTask = bridge1.GetOrStartRetryAsync();
        Assert.NotNull(postSettledTask);
        Assert.True(postSettledTask!.IsCompletedSuccessfully);
        Assert.Equal(1, Volatile.Read(ref invocations));
        Assert.Null(bridge1.RetryTeardown);

        // 2. When the first shared retry attempt faults with BridgeTeardownException, a subsequent settle starts attempt 2 and succeeds.
        var invocations2 = 0;
        var failEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> secondAttemptRetry = () =>
        {
            Interlocked.Increment(ref invocations2);
            return Task.CompletedTask;
        };
        Func<Task> firstAttemptRetry = async () =>
        {
            Interlocked.Increment(ref invocations2);
            failEntered.TrySetResult(true);
            await failRelease.Task.ConfigureAwait(false);
            throw new BridgeTeardownException("still busy", new IOException("still busy"), secondAttemptRetry);
        };

        using var stopCts2 = new CancellationTokenSource();
        var bridge2 = new TrayApplication.Bridge(vault, virtualUsb: true, stopCts2, Task.CompletedTask)
        {
            RetryTeardown = firstAttemptRetry
        };

        var attempt1 = bridge2.GetOrStartRetryAsync();
        Assert.NotNull(attempt1);
        await failEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var overlappingAttempt1 = bridge2.GetOrStartRetryAsync();
        Assert.Same(attempt1, overlappingAttempt1);
        Assert.Equal(1, Volatile.Read(ref invocations2));

        failRelease.TrySetResult(true);
        await Assert.ThrowsAsync<BridgeTeardownException>(() => attempt1!.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<BridgeTeardownException>(() => overlappingAttempt1!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref invocations2));
        Assert.Same(secondAttemptRetry, bridge2.RetryTeardown);

        Assert.Null(await TrayApplication.SettleStoppingBridgeAsync(bridge2).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, Volatile.Read(ref invocations2));
        Assert.Null(bridge2.RetryTeardown);
    }

    [Fact]
    public void Settings_ui_and_add_drive_dialog_never_hide_options_or_resize_and_fit_within_640_dip()
    {
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "layout-vault")).FullName;
        var loc1 = VaultStorage.GoogleDrivePrefix + "layout-first-" + Guid.NewGuid().ToString("N");
        var loc2 = VaultStorage.GoogleDrivePrefix + "layout-second-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(loc1, vaultDir));
        VaultStorage.Register(new WindowPagesTests.DriveFolder(loc2, vaultDir));

        var firstVault = new VaultProfile
        {
            Id = "layout-v1",
            Name = "FirstVault",
            EncryptedFolder = loc1,
            DrivePath = "/My Drive",
            IsMyDriveRoot = true,
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "sync", "FirstVault")
        };
        // Tallest VaultSettingsSheet case: index > 0 ("いちばん上に移す") + top-level subfolder ("「PlainDrive」フォルダーへ移す")
        // + Dokan installed (sub-options visible) + both danger rows ("一覧から削除" & "フォルダーの削除").
        var topLevelSubfolder = new VaultProfile
        {
            Id = "layout-v2",
            Name = "TopLevelSubfolderVault",
            EncryptedFolder = loc2,
            DrivePath = "/My Drive/TopLevelSubfolderVault",
            IsMyDriveRoot = false,
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "sync", "TopLevelSubfolderVault"),
            UsbDriveMount = false
        };

        var prevSettings = AppSettings.PathForTesting.Value;
        var prevSignedIn = Google.GoogleAccount.SignedInForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            AppSettings.PathForTesting.Value = Path.Combine(_root, "layout-settings.json");
            new AppSettings { Vaults = [firstVault, topLevelSubfolder] }.Save();
            Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
            StoreLicense.LicensedForTesting.Value = true;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [topLevelSubfolder.Id] = 'Z' };

            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);

                static double MeasureDialogHeight(Window dialog, double width)
                {
                    var content = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                    content.InvalidateMeasure();
                    content.Measure(new Size(width, double.PositiveInfinity));
                    content.Arrange(new Rect(0, 0, width, content.DesiredSize.Height));
                    content.UpdateLayout();
                    return content.DesiredSize.Height;
                }

                var mainWindow = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    // ---- 1. "ドライブの設定" (BuildVaultSettingsWindow)
                    var settingsWin = mainWindow.BuildVaultSettingsWindow(topLevelSubfolder.Id);
                    Assert.NotNull(settingsWin);
                    Assert.Equal(SizeToContent.Height, settingsWin!.SizeToContent);
                    var usbToggle = FindByAutomationId<ToggleButton>(settingsWin!, "UsbDriveMountToggle");
                    var subOptions = FindByAutomationId<StackPanel>(settingsWin!, "UsbDriveSubOptions");
                    var letterCombo = FindByAutomationId<ComboBox>(settingsWin!, "UsbDriveLetterCombo");
                    var openUsbBtn = FindByAutomationId<Button>(settingsWin!, "OpenUsbDriveButton");
                    var sharedToggle = FindByAutomationId<ToggleButton>(settingsWin!, "UsbAllowOtherSessionsToggle");
                    Assert.NotNull(usbToggle);
                    Assert.NotNull(subOptions);
                    Assert.NotNull(letterCombo);
                    Assert.NotNull(openUsbBtn);
                    Assert.NotNull(sharedToggle);

                    const string usbReason = "「仮想 USB ドライブとしてマウント」をオンにすると設定できます";
                    Assert.Equal(Visibility.Visible, subOptions!.Visibility);
                    Assert.Equal(1.0, subOptions.Opacity);
                    Assert.False(letterCombo!.IsEnabled);
                    Assert.Equal(1.0, letterCombo.Opacity);
                    Assert.Equal(usbReason, letterCombo.ToolTip as string);
                    var subLabelPanels = subOptions.Children.OfType<Grid>().Select(row => row.Children[0]).ToList();
                    Assert.Equal(2, subLabelPanels.Count);
                    Assert.All(subLabelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));
                    Assert.False(openUsbBtn!.IsEnabled);
                    Assert.Equal(usbReason, openUsbBtn.ToolTip as string);
                    Assert.Equal(CryptDriveWindow.DisabledOpacity, openUsbBtn.Opacity);
                    Assert.False(sharedToggle!.IsEnabled);

                    var idleDangerNote = FindByAutomationId<TextBlock>(settingsWin!, "DangerTransferNote");
                    Assert.NotNull(idleDangerNote);
                    Assert.Equal(Visibility.Hidden, idleDangerNote!.Visibility);

                    var heightOff = MeasureDialogHeight(settingsWin!, CryptDriveWindow.VaultSettingsWidth);
                    Assert.True(heightOff <= 630.0, $"VaultSettingsWindow worst-case height {heightOff:0.##} DIP exceeded 630 DIP (1080p @ 150% MaxHeight is 640 DIP).");

                    // Toggle OFF -> ON -> OFF: height delta MUST be exactly 0.0 DIP.
                    usbToggle!.IsChecked = true;
                    usbToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.True(letterCombo.IsEnabled);
                    Assert.Equal(1.0, letterCombo.Opacity);
                    Assert.All(subLabelPanels, label => Assert.Equal(1.0, label.Opacity));
                    Assert.True(openUsbBtn.IsEnabled);
                    Assert.Equal(1.0, openUsbBtn.Opacity);
                    Assert.True(sharedToggle.IsEnabled);
                    var heightOn = MeasureDialogHeight(settingsWin!, CryptDriveWindow.VaultSettingsWidth);
                    Assert.Equal(0.0, Math.Abs(heightOn - heightOff));

                    usbToggle.IsChecked = false;
                    usbToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(Visibility.Visible, subOptions.Visibility);
                    Assert.False(letterCombo.IsEnabled);
                    Assert.Equal(1.0, letterCombo.Opacity);
                    Assert.All(subLabelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));
                    Assert.False(openUsbBtn.IsEnabled);
                    Assert.False(sharedToggle.IsEnabled);
                    var heightOffAgain = MeasureDialogHeight(settingsWin!, CryptDriveWindow.VaultSettingsWidth);
                    Assert.Equal(0.0, Math.Abs(heightOffAgain - heightOff));
                    mainWindow.CloseVaultSettingsForTesting();

                    // Tallest absolute worst-case: also busy with active transfer (DangerTransferNote switches Hidden -> Visible with 0.0 DIP height delta).
                    var busyJob = new TransferJob("upload.bin", "/", (_, _) => Task.CompletedTask, vaultId: topLevelSubfolder.Id);
                    mainWindow.Queue.Jobs.Add(busyJob);
                    try
                    {
                        var busyWin = mainWindow.BuildVaultSettingsWindow(topLevelSubfolder.Id);
                        Assert.NotNull(busyWin);
                        var busyDangerNote = FindByAutomationId<TextBlock>(busyWin!, "DangerTransferNote");
                        Assert.NotNull(busyDangerNote);
                        Assert.Equal(Visibility.Visible, busyDangerNote!.Visibility);
                        var busyHeight = MeasureDialogHeight(busyWin!, CryptDriveWindow.VaultSettingsWidth);
                        Assert.True(busyHeight <= 630.0, $"VaultSettingsWindow worst-case (busy=true) height {busyHeight:0.##} DIP exceeded 630 DIP (1080p @ 150% MaxHeight is 640 DIP).");
                        Assert.Equal(0.0, Math.Abs(busyHeight - heightOff));
                        mainWindow.CloseVaultSettingsForTesting();
                    }
                    finally
                    {
                        mainWindow.Queue.Jobs.Remove(busyJob);
                    }

                    // ---- 2. "ドライブを追加" (BuildAddVaultWindow) with 2 signed-in Google accounts (worst-case height: account picker + caption)
                    var prevAccounts = Google.GoogleAccounts.ForTesting.Value;
                    var twoAccounts = Google.GoogleAccountRegistry.Simulating("someone@example.com");
                    twoAccounts.AddForTesting("second@example.com");
                    Google.GoogleAccounts.ForTesting.Value = twoAccounts;
                    Window? addWin = null;
                    try
                    {
                        addWin = mainWindow.BuildAddVaultWindow();
                        Assert.Equal(SizeToContent.Height, addWin.SizeToContent);
                        var addScroll = FindByAutomationId<ScrollViewer>(addWin, "AddVaultScroll");
                        var accountCaption = FindByAutomationId<TextBlock>(addWin, "CloudAccountCaption");
                        var nameInput = FindByAutomationId<TextBox>(addWin, "AddDriveNameInput");
                        var nameStatus = FindByAutomationId<TextBlock>(addWin, "AddDriveNameStatus");
                        var usbRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeUsbRadio");
                        var explorerRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeExplorerRadio");
                        var letterRow = FindByAutomationId<StackPanel>(addWin, "AddDriveUsbLetterRow");
                        var addLetterCombo = FindByAutomationId<ComboBox>(addWin, "AddDriveUsbLetterCombo");
                        var addErrorText = FindByAutomationId<TextBlock>(addWin, "AddDriveErrorText");
                        var confirmBtn = FindByAutomationId<Button>(addWin, "AddDriveConfirmButton");
                        Assert.NotNull(addScroll);
                        Assert.NotNull(accountCaption);
                        Assert.Null(FindByAutomationId<RadioButton>(addWin, "AddDriveMyDriveRootRadio"));
                        Assert.Null(FindByAutomationId<RadioButton>(addWin, "AddDriveFolderRadio"));
                        Assert.Null(FindByAutomationId<DockPanel>(addWin, "AddDriveFolderPickerRow"));
                        Assert.Null(FindByAutomationId<Button>(addWin, "AddDrivePickFolderButton"));
                        Assert.Null(FindByAutomationId<TextBlock>(addWin, "AddDriveSelectedFolderPath"));
                        Assert.NotNull(nameInput);
                        Assert.NotNull(nameStatus);
                        Assert.NotNull(usbRadio);
                        Assert.NotNull(explorerRadio);
                        Assert.NotNull(letterRow);
                        Assert.NotNull(addLetterCombo);
                        Assert.NotNull(addErrorText);
                        Assert.NotNull(confirmBtn);
                        // AddDriveErrorText lives outside AddVaultScroll (right above the footer), starts Collapsed, and wraps untruncated on post-submit error.
                        Assert.Null(FindByAutomationId<TextBlock>(addScroll!, "AddDriveErrorText"));
                        Assert.Equal(Visibility.Collapsed, addErrorText!.Visibility);
                        Assert.Equal(TextWrapping.Wrap, addErrorText.TextWrapping);
                        Assert.Equal(TextTrimming.None, addErrorText.TextTrimming);
                        var letterLabel = Assert.IsType<TextBlock>(letterRow!.Children[0]);

                        // Initial state: USB selected -> letter visible & enabled.
                        Assert.Equal(Visibility.Visible, letterRow.Visibility);
                        Assert.True(addLetterCombo!.IsEnabled);
                        Assert.Equal(1.0, addLetterCombo.Opacity);
                        Assert.Equal(1.0, letterLabel.Opacity);

                        var addInitialHeight = MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth);
                        Assert.True(addInitialHeight <= 640.0, $"AddVaultWindow (2 accounts) height {addInitialHeight:0.##} DIP exceeded 640 DIP (1080p @ 150% MaxHeight is 640 DIP).");
                        Assert.Equal(0.0, addScroll.ScrollableHeight);
                        Assert.NotEqual(Visibility.Visible, addScroll.ComputedVerticalScrollBarVisibility);

                        // Clearing/typing AddDriveNameInput updates AddDriveNameStatus inline with 0.0 DIP height delta and keeps AddDriveErrorText Collapsed.
                        nameInput!.Text = "";
                        Assert.Equal("表示名を入力してください。", nameStatus!.Text);
                        Assert.Equal(System.Windows.Media.Brushes.IndianRed, nameStatus.Foreground);
                        Assert.Equal(1.0, nameStatus.Opacity);
                        Assert.Equal("表示名を入力してください。", nameStatus.ToolTip as string);
                        Assert.Equal(Visibility.Collapsed, addErrorText.Visibility);
                        Assert.Equal(0.0, Math.Abs(MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth) - addInitialHeight));
                        Assert.NotEqual(Visibility.Visible, addScroll.ComputedVerticalScrollBarVisibility);

                        // Post-submit invalid confirmation reveals AddDriveErrorText wrapped untruncated above the footer within <= 640 DIP.
                        confirmBtn!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.Equal(Visibility.Visible, addErrorText.Visibility);
                        Assert.Equal("表示名を入力してください。", addErrorText.Text);
                        Assert.Equal(TextWrapping.Wrap, addErrorText.TextWrapping);
                        Assert.Equal(TextTrimming.None, addErrorText.TextTrimming);
                        var errorShownHeight = MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth);
                        Assert.True(errorShownHeight <= 640.0, $"AddVaultWindow with AddDriveErrorText visible height {errorShownHeight:0.##} DIP exceeded 640 DIP.");

                        // Long multi-clause post-submit error message (e.g. 503 Google Drive API error) wraps fully without CharacterEllipsis and still fits <= 640 DIP.
                        const string longApiError = "Google ドライブ API が一時的に利用できません（HTTP 503 Service Unavailable）。ネットワーク接続とアカウント状態を確認のうえ、しばらく待ってからもう一度お試しください。";
                        addErrorText.Text = longApiError;
                        Assert.Equal(longApiError, addErrorText.Text);
                        Assert.Equal(TextWrapping.Wrap, addErrorText.TextWrapping);
                        Assert.Equal(TextTrimming.None, addErrorText.TextTrimming);
                        var longErrorHeight = MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth);
                        Assert.True(longErrorHeight > errorShownHeight, "Expected long multi-clause error to wrap across multiple lines without truncation.");
                        Assert.True(longErrorHeight <= 640.0, $"AddVaultWindow with long wrapped AddDriveErrorText height {longErrorHeight:0.##} DIP exceeded 640 DIP.");

                        // Typing a valid name clears AddDriveErrorText back to Collapsed and restores exact initial height (0.0 DIP delta).
                        nameInput.Text = "マイドライブ";
                        Assert.Equal("エクスプローラーや仮想 USB ドライブのボリューム名として表示されます。", nameStatus.Text);
                        Assert.Equal(0.72, nameStatus.Opacity);
                        Assert.Null(nameStatus.ToolTip);
                        Assert.Equal(Visibility.Collapsed, addErrorText.Visibility);
                        Assert.Equal(0.0, Math.Abs(MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth) - addInitialHeight));

                        // Toggle Explorer mode ON -> USB letter row stays visible & disabled (ComboBox keeps Opacity 1.0 to avoid double-dimming), 0.0 height change.
                        explorerRadio!.IsChecked = true;
                        Assert.Equal(Visibility.Visible, letterRow.Visibility);
                        Assert.False(addLetterCombo.IsEnabled);
                        Assert.Equal(1.0, addLetterCombo.Opacity);
                        Assert.Equal("「仮想 USB ドライブ」を選ぶと指定できます", addLetterCombo.ToolTip as string);
                        Assert.Equal(CryptDriveWindow.DisabledOpacity, letterLabel.Opacity);
                        Assert.Equal(Visibility.Collapsed, addErrorText.Visibility);
                        Assert.Equal(0.0, Math.Abs(MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth) - addInitialHeight));

                        // Toggle USB mode back ON -> USB letter row enabled, 0.0 height change.
                        usbRadio!.IsChecked = true;
                        Assert.Equal(Visibility.Visible, letterRow.Visibility);
                        Assert.True(addLetterCombo.IsEnabled);
                        Assert.Equal(1.0, addLetterCombo.Opacity);
                        Assert.Null(addLetterCombo.ToolTip);
                        Assert.Equal(1.0, letterLabel.Opacity);
                        Assert.Equal(Visibility.Collapsed, addErrorText.Visibility);
                        Assert.Equal(0.0, Math.Abs(MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth) - addInitialHeight));

                        // Live Dokan install detection inside BuildAddVaultWindow: opening without Dokan disables Virtual USB;
                        // transitioning IsDriverInstalled false -> true and refreshing automatically enables & selects Virtual USB.
                        addWin.Close();
                        DokanUsbDriveProvider.DriverInstalledForTesting.Value = false;
                        addWin = mainWindow.BuildAddVaultWindow();
                        var uninstalledUsbRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeUsbRadio");
                        var uninstalledExplorerRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeExplorerRadio");
                        Assert.NotNull(uninstalledUsbRadio);
                        Assert.NotNull(uninstalledExplorerRadio);
                        Assert.False(uninstalledUsbRadio!.IsEnabled);
                        Assert.False(uninstalledUsbRadio.IsChecked);
                        Assert.True(uninstalledExplorerRadio!.IsChecked);
                        Assert.Null(FindByAutomationId<ComboBox>(addWin, "AddDriveUsbLetterCombo"));

                        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
                        mainWindow.Refresh();
                        var installedUsbRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeUsbRadio");
                        var installedExplorerRadio = FindByAutomationId<RadioButton>(addWin, "AddDriveModeExplorerRadio");
                        var installedLetterCombo = FindByAutomationId<ComboBox>(addWin, "AddDriveUsbLetterCombo");
                        Assert.NotNull(installedUsbRadio);
                        Assert.NotNull(installedExplorerRadio);
                        Assert.NotNull(installedLetterCombo);
                        Assert.True(installedUsbRadio!.IsEnabled);
                        Assert.True(installedUsbRadio.IsChecked);
                        Assert.False(installedExplorerRadio!.IsChecked);
                        Assert.True(installedLetterCombo!.IsEnabled);
                    }
                    finally
                    {
                        addWin?.Close();
                        Google.GoogleAccounts.ForTesting.Value = prevAccounts;
                    }
                }
                finally
                {
                    mainWindow.AllowClose = true;
                    mainWindow.Close();
                }
            });
        }
        finally
        {
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
            AppSettings.PathForTesting.Value = prevSettings;
            Loc.SetForTesting(Loc.Source);
        }
    }

    // ---------------------------------------------------------------- Cross-Port Batch #3 Regression Tests (A-01, A-02, C-03)

    [Fact]
    public void CrossPortBatch3_A01_NonDestructive_DriveIcon_Registry_Preserves_OtherApp_And_User_Entries()
    {
        Assert.True(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"C:\Program Files\WindowsApps\hinatamaxxx.PlainDrive_1.0.0.0_x64__abc\PlainDrive.exe,0"));
        Assert.True(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"""C:\Program Files\WindowsApps\hinatamaxxx.PlainDrive_1.0.0.0_x64__abc\PlainDrive.exe"",0"));
        Assert.True(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"""C:\Users\tester\AppData\Local\PlainDrive\PlainDrive.ico"",0"));
        Assert.True(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"""C:\Users\tester\AppData\Local\PlainDrive\PlainDrive-dev.ico"",0"));
        Assert.True(DokanUsbDriveProvider.IsOwnedDefaultIconValue($"\"{AppIcon.IconFile}\",0"));
        Assert.False(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"C:\Program Files\WindowsApps\hinatamaxxx.CryptDrive_1.0.0.0_x64__abc\CryptDrive.exe,0"));
        Assert.False(DokanUsbDriveProvider.IsOwnedDefaultIconValue(@"C:\custom\my.ico,0"));
        Assert.False(DokanUsbDriveProvider.IsOwnedDefaultIconValue(""));
        Assert.False(DokanUsbDriveProvider.IsOwnedDefaultIconValue(null));

        var testRegBase = $@"Software\CryptDriveTests\Batch3-A01-{Guid.NewGuid():N}";
        var prevBase = DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value;
        var prevSkip = DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value;
        DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = false;
        DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = testRegBase;
        try
        {
            // 1. Existing CryptDriveManaged = 1 key on W must be skipped by RegisterDriveIcon and untouched by Unregister/Cleanup.
            using (var wKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\W"))
            {
                wKey.SetValue("CryptDriveManaged", 1, Microsoft.Win32.RegistryValueKind.DWord);
                using var wIcon = wKey.CreateSubKey("DefaultIcon");
                wIcon.SetValue("", @"""C:\Program Files\WindowsApps\hinatamaxxx.CryptDrive_1.0.0.0_x64__abc\CryptDrive.exe"",0");
            }
            Assert.False(DokanUsbDriveProvider.RegisterDriveIcon('W'));
            Assert.False(DokanUsbDriveProvider.UnregisterDriveIcon('W'));
            DokanUsbDriveProvider.CleanupStaleDriveIcons(MaskFor('C'));
            using (var wCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\W"))
            {
                Assert.NotNull(wCheck);
                Assert.Equal(1, wCheck!.GetValue("CryptDriveManaged"));
                Assert.Null(wCheck.GetValue(AppBrand.DriveIconMarker));
                using var wIconCheck = wCheck.OpenSubKey("DefaultIcon");
                Assert.Equal(@"""C:\Program Files\WindowsApps\hinatamaxxx.CryptDrive_1.0.0.0_x64__abc\CryptDrive.exe"",0", wIconCheck?.GetValue(""));
            }

            // 2. Existing user custom subkey on V (no PlainDriveManaged) must be skipped by RegisterDriveIcon without writing anything.
            using (var vKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\V"))
            using (var vLabel = vKey.CreateSubKey("DefaultLabel"))
                vLabel.SetValue("", "User USB");
            Assert.False(DokanUsbDriveProvider.RegisterDriveIcon('V'));
            using (var vCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\V"))
            {
                Assert.NotNull(vCheck);
                Assert.Null(vCheck!.GetValue(AppBrand.DriveIconMarker));
                Assert.Null(vCheck.OpenSubKey("DefaultIcon"));
                using var vLabelCheck = vCheck.OpenSubKey("DefaultLabel");
                Assert.Equal("User USB", vLabelCheck?.GetValue(""));
            }

            // 3. Prior-version MSIX PlainDrive icon + coexisting custom value & subkey on U:
            //    CleanupStaleDriveIcons removes PlainDriveManaged and owned DefaultIcon (deleting empty DefaultIcon)
            //    while preserving the drive key and user's coexisting value/subkey.
            using (var uKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\U"))
            {
                uKey.SetValue(AppBrand.DriveIconMarker, 1, Microsoft.Win32.RegistryValueKind.DWord);
                uKey.SetValue("UserNote", "keep-me", Microsoft.Win32.RegistryValueKind.String);
                using (var uIcon = uKey.CreateSubKey("DefaultIcon"))
                    uIcon.SetValue("", @"C:\Program Files\WindowsApps\hinatamaxxx.PlainDrive_1.0.0.0_x64__abc\PlainDrive.exe,0");
                using (var uLabel = uKey.CreateSubKey("DefaultLabel"))
                    uLabel.SetValue("", "Keep Label");
            }
            DokanUsbDriveProvider.CleanupStaleDriveIcons(MaskFor('C'));
            using (var uCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\U"))
            {
                Assert.NotNull(uCheck);
                Assert.Null(uCheck!.GetValue(AppBrand.DriveIconMarker));
                Assert.Equal("keep-me", uCheck.GetValue("UserNote"));
                Assert.Null(uCheck.OpenSubKey("DefaultIcon"));
                using var uLabelCheck = uCheck.OpenSubKey("DefaultLabel");
                Assert.Equal("Keep Label", uLabelCheck?.GetValue(""));
            }

            // 4. PlainDriveManaged = 1 with a user-customized DefaultIcon on T:
            //    UnregisterDriveIcon removes only PlainDriveManaged and preserves user's custom DefaultIcon.
            using (var tKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\T"))
            {
                tKey.SetValue(AppBrand.DriveIconMarker, 1, Microsoft.Win32.RegistryValueKind.DWord);
                using var tIcon = tKey.CreateSubKey("DefaultIcon");
                tIcon.SetValue("", @"C:\custom\user.ico,0");
            }
            Assert.True(DokanUsbDriveProvider.UnregisterDriveIcon('T'));
            using (var tCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\T"))
            {
                Assert.NotNull(tCheck);
                Assert.Null(tCheck!.GetValue(AppBrand.DriveIconMarker));
                using var tIconCheck = tCheck.OpenSubKey("DefaultIcon");
                Assert.Equal(@"C:\custom\user.ico,0", tIconCheck?.GetValue(""));
            }

            // 5. Pure PlainDrive-registered key on S is removed completely once both DefaultIcon and S become empty.
            Assert.True(DokanUsbDriveProvider.RegisterDriveIcon('S'));
            Assert.True(DokanUsbDriveProvider.UnregisterDriveIcon('S'));
            using (var sCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\S"))
                Assert.Null(sCheck);

            // 6. PlainDriveManaged = 1 with owned DefaultIcon value AND an extra custom value inside DefaultIcon on R:
            //    UnregisterDriveIcon removes owned default icon value first and then PlainDriveManaged while preserving
            //    the non-empty DefaultIcon subkey and custom value.
            using (var rKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\R"))
            {
                rKey.SetValue(AppBrand.DriveIconMarker, 1, Microsoft.Win32.RegistryValueKind.DWord);
                using var rIcon = rKey.CreateSubKey("DefaultIcon");
                rIcon.SetValue("", $"\"{AppIcon.IconFile}\",0");
                rIcon.SetValue("UserExtra", "keep-icon-extra", Microsoft.Win32.RegistryValueKind.String);
            }
            Assert.True(DokanUsbDriveProvider.UnregisterDriveIcon('R'));
            using (var rCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\R"))
            {
                Assert.NotNull(rCheck);
                Assert.Null(rCheck!.GetValue(AppBrand.DriveIconMarker));
                using var rIconCheck = rCheck.OpenSubKey("DefaultIcon");
                Assert.NotNull(rIconCheck);
                Assert.Null(rIconCheck!.GetValue(""));
                Assert.Equal("keep-icon-extra", rIconCheck.GetValue("UserExtra"));
            }

            // 7. PlainDriveManaged = 1 without a DefaultIcon subkey on Q cleans up cleanly and removes empty Q key.
            using (var qKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{testRegBase}\Q"))
                qKey.SetValue(AppBrand.DriveIconMarker, 1, Microsoft.Win32.RegistryValueKind.DWord);
            Assert.True(DokanUsbDriveProvider.UnregisterDriveIcon('Q'));
            using (var qCheck = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{testRegBase}\Q"))
                Assert.Null(qCheck);
        }
        finally
        {
            DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = prevBase;
            DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = prevSkip;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRegBase, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void CrossPortBatch3_A02_SHCNE_DRIVEREMOVED_Emitted_When_Free_And_Suppressed_When_Reclaimed()
    {
        var freeLetter = DokanUsbDriveProvider.PickFreeDriveLetter();
        var testRegBase = $@"Software\CryptDriveTests\Batch3-A02-{Guid.NewGuid():N}";
        var prevBase = DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value;
        var prevSkip = DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value;
        var prevDos = DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value;
        var prevNotify = DokanUsbDriveProvider.ShellNotifyForTesting.Value;

        var events = new List<(uint EventId, string? Path)>();
        DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = false;
        DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = testRegBase;
        DokanUsbDriveProvider.ShellNotifyForTesting.Value = (eventId, item1) => events.Add((eventId, item1));
        try
        {
            // 1. Free drive letter on OS -> SHCNE_DRIVEREMOVED and SHCNE_ASSOCCHANGED are both emitted.
            DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value = _ => false;
            Assert.True(DokanUsbDriveProvider.IsDriveLetterCurrentlyFreeOnOs(freeLetter));
            Assert.True(DokanUsbDriveProvider.RegisterDriveIcon(freeLetter));

            DokanUsbDriveProvider.FinalizeUnmountedDriveLetter(freeLetter);

            Assert.Contains((DokanUsbDriveProvider.SHCNE_DRIVEREMOVED, $"{freeLetter}:\\"), events);
            Assert.Contains((DokanUsbDriveProvider.SHCNE_ASSOCCHANGED, (string?)null), events);

            // 2. Drive letter reclaimed by another mount during drain -> SHCNE_DRIVEREMOVED is suppressed,
            //    while SHCNE_ASSOCCHANGED still fires because our owned icon was removed.
            events.Clear();
            Assert.True(DokanUsbDriveProvider.RegisterDriveIcon(freeLetter));
            DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value = c => c == freeLetter;
            Assert.False(DokanUsbDriveProvider.IsDriveLetterCurrentlyFreeOnOs(freeLetter));

            DokanUsbDriveProvider.FinalizeUnmountedDriveLetter(freeLetter);

            Assert.DoesNotContain(events, e => e.EventId == DokanUsbDriveProvider.SHCNE_DRIVEREMOVED);
            Assert.Contains((DokanUsbDriveProvider.SHCNE_ASSOCCHANGED, (string?)null), events);

            // 3. Reclaimed letter with no owned icon removed -> neither notification fires.
            events.Clear();
            DokanUsbDriveProvider.FinalizeUnmountedDriveLetter(freeLetter);
            Assert.Empty(events);
        }
        finally
        {
            DokanUsbDriveProvider.ShellNotifyForTesting.Value = prevNotify;
            DokanUsbDriveProvider.IsDosDriveDefinedForTesting.Value = prevDos;
            DokanUsbDriveProvider.DriveIconRegistryBaseForTesting.Value = prevBase;
            DokanUsbDriveProvider.SkipDriveIconRegistryForTesting.Value = prevSkip;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRegBase, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void CrossPortBatch3_C03_DedicatedExplorer_Remains_Enabled_While_VirtualUsb_Mount_Is_Pending()
    {
        var vault = new VaultProfile
        {
            Id = "batch3-c03-usb-pending",
            Name = "PendingUsbDrive",
            EncryptedFolder = "googledrive:batch3-c03",
            DrivePath = "/My Drive/PendingUsbDrive",
            ExplorerSync = false,
            SyncFolder = "",
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        var settingsPath = Path.Combine(_root, "c03-settings.json");
        var prevSettings = AppSettings.PathForTesting.Value;
        var prevSignedIn = Google.GoogleAccount.SignedInForTesting.Value;
        var prevClient = Google.GoogleAuth.ClientFileForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;

        AppSettings.PathForTesting.Value = settingsPath;
        new AppSettings { Vaults = [vault] }.Save();
        Google.GoogleAccount.SignedInForTesting.Value = "pending-usb@example.com";
        Google.GoogleAuth.ClientFileForTesting.Value = Path.Combine(_root, "no-c03-client.json");
        StoreLicense.LicensedForTesting.Value = true;
        DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
        DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char>();
        NativeUnlock.Connect(vault);

        try
        {
            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);
                var window = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var page = window.BuildPageForTesting(CryptDriveWindow.Page.Vaults, CryptDriveWindow.DefaultWidth);
                    static IEnumerable<Button> CollectButtons(DependencyObject root)
                    {
                        if (root is Button btn) yield return btn;
                        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                            foreach (var nested in CollectButtons(child)) yield return nested;
                    }
                    var buttons = CollectButtons(page).ToList();
                    var openExplorer = buttons.Single(b => CollectText(b).Contains("エクスプローラーで開く"));
                    var openDedicated = buttons.Single(b => CollectText(b).Contains("PlainDriveで開く"));

                    Assert.False(openExplorer.IsEnabled);
                    Assert.Equal(CryptDriveWindow.PreparingConnection, openExplorer.ToolTip as string);
                    Assert.True(openDedicated.IsEnabled);
                }
                finally
                {
                    window.AllowClose = true;
                    window.Close();
                }
            });
        }
        finally
        {
            NativeUnlock.Forget(vault);
            AppSettings.PathForTesting.Value = prevSettings;
            Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
            Google.GoogleAuth.ClientFileForTesting.Value = prevClient;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
        }
    }

    // ---------------------------------------------------------------- Cross-Port Batch #4 Regression Tests (UIA Toggle, 4K 300% <= 620 DIP)

    [Fact]
    public void CrossPortBatch4_ToggleSwitch_UIA_TogglePattern_updates_UsbDriveSubOptions_and_opacities_in_lockstep()
    {
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "batch4-uia-toggle")).FullName;
        var loc = VaultStorage.GoogleDrivePrefix + "batch4-uia-toggle-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(loc, vaultDir));

        var vault = new VaultProfile
        {
            Id = "batch4-uia-v1",
            Name = "UiaToggleVault",
            EncryptedFolder = loc,
            DrivePath = "/My Drive/UiaToggleVault",
            IsMyDriveRoot = false,
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "sync", "UiaToggleVault"),
            UsbDriveMount = false
        };

        var prevSettings = AppSettings.PathForTesting.Value;
        var prevSignedIn = Google.GoogleAccount.SignedInForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        try
        {
            AppSettings.PathForTesting.Value = Path.Combine(_root, "batch4-uia-settings.json");
            new AppSettings { Vaults = [vault] }.Save();
            Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
            StoreLicense.LicensedForTesting.Value = true;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [vault.Id] = 'Z' };

            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);
                var mainWindow = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    var settingsWin = mainWindow.BuildVaultSettingsWindow(vault.Id);
                    Assert.NotNull(settingsWin);
                    var usbToggle = FindByAutomationId<ToggleButton>(settingsWin!, "UsbDriveMountToggle");
                    var subOptions = FindByAutomationId<StackPanel>(settingsWin!, "UsbDriveSubOptions");
                    var letterCombo = FindByAutomationId<ComboBox>(settingsWin!, "UsbDriveLetterCombo");
                    var openUsbBtn = FindByAutomationId<Button>(settingsWin!, "OpenUsbDriveButton");
                    var sharedToggle = FindByAutomationId<ToggleButton>(settingsWin!, "UsbAllowOtherSessionsToggle");
                    Assert.NotNull(usbToggle);
                    Assert.NotNull(subOptions);
                    Assert.NotNull(letterCombo);
                    Assert.NotNull(openUsbBtn);
                    Assert.NotNull(sharedToggle);

                    var subLabelPanels = subOptions!.Children.OfType<Grid>().Select(row => row.Children[0]).ToList();
                    Assert.Equal(2, subLabelPanels.Count);

                    // Initially OFF: dependent sub-options are disabled and labels dimmed.
                    Assert.False(usbToggle!.IsChecked == true);
                    Assert.False(letterCombo!.IsEnabled);
                    Assert.False(openUsbBtn!.IsEnabled);
                    Assert.False(sharedToggle!.IsEnabled);
                    Assert.All(subLabelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));

                    // Invoke UI Automation IToggleProvider.Toggle() (which raises Checked/Unchecked without Click).
                    var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(usbToggle);
                    var toggleProvider = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IToggleProvider>(
                        peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle));

                    // OFF -> ON via UIA TogglePattern.Toggle()
                    toggleProvider.Toggle();
                    Assert.True(usbToggle.IsChecked == true);
                    Assert.True(letterCombo.IsEnabled);
                    Assert.True(openUsbBtn.IsEnabled);
                    Assert.True(sharedToggle.IsEnabled);
                    Assert.All(subLabelPanels, label => Assert.Equal(1.0, label.Opacity));

                    // ON -> OFF via UIA TogglePattern.Toggle()
                    toggleProvider.Toggle();
                    Assert.False(usbToggle.IsChecked == true);
                    Assert.False(letterCombo.IsEnabled);
                    Assert.False(openUsbBtn.IsEnabled);
                    Assert.False(sharedToggle.IsEnabled);
                    Assert.All(subLabelPanels, label => Assert.Equal(CryptDriveWindow.DisabledOpacity, label.Opacity));

                    mainWindow.CloseVaultSettingsForTesting();
                }
                finally
                {
                    mainWindow.AllowClose = true;
                    mainWindow.Close();
                }
            });
        }
        finally
        {
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
            AppSettings.PathForTesting.Value = prevSettings;
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public void CrossPortBatch4_4K_300pct_VaultSettings_and_AddVault_fit_within_620_DIP_and_OpenUsbDriveButton_is_compact()
    {
        var vaultDir = Directory.CreateDirectory(Path.Combine(_root, "batch4-4k-fit")).FullName;
        var loc1 = VaultStorage.GoogleDrivePrefix + "batch4-first-" + Guid.NewGuid().ToString("N");
        var loc2 = VaultStorage.GoogleDrivePrefix + "batch4-second-" + Guid.NewGuid().ToString("N");
        VaultStorage.Register(new WindowPagesTests.DriveFolder(loc1, vaultDir));
        VaultStorage.Register(new WindowPagesTests.DriveFolder(loc2, vaultDir));

        var firstVault = new VaultProfile
        {
            Id = "batch4-v1",
            Name = "FirstVault",
            EncryptedFolder = loc1,
            DrivePath = "/My Drive",
            IsMyDriveRoot = true,
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "sync", "FirstVault")
        };
        var secondVault = new VaultProfile
        {
            Id = "batch4-v2",
            Name = "SecondVault",
            EncryptedFolder = loc2,
            DrivePath = "/My Drive/SecondVault",
            IsMyDriveRoot = false,
            ExplorerSync = true,
            SyncFolder = Path.Combine(_root, "sync", "SecondVault"),
            UsbDriveMount = true,
            UsbDriveLetter = "Z"
        };

        var prevSettings = AppSettings.PathForTesting.Value;
        var prevSignedIn = Google.GoogleAccount.SignedInForTesting.Value;
        var prevLicensed = StoreLicense.LicensedForTesting.Value;
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        var prevMounts = DokanUsbDriveProvider.MountedLettersForTesting.Value;
        var prevAccounts = Google.GoogleAccounts.ForTesting.Value;
        try
        {
            AppSettings.PathForTesting.Value = Path.Combine(_root, "batch4-4k-settings.json");
            new AppSettings { Vaults = [firstVault, secondVault] }.Save();
            Google.GoogleAccount.SignedInForTesting.Value = "someone@example.com";
            Google.GoogleAccounts.ForTesting.Value = Google.GoogleAccountRegistry.Simulating("someone@example.com");
            StoreLicense.LicensedForTesting.Value = true;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = new Dictionary<string, char> { [secondVault.Id] = 'Z' };

            OnSta(() =>
            {
                Loc.SetForTesting(Loc.Source);

                static double MeasureDialogHeight(Window dialog, double width)
                {
                    var content = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                    content.InvalidateMeasure();
                    content.Measure(new Size(width, double.PositiveInfinity));
                    content.Arrange(new Rect(0, 0, width, content.DesiredSize.Height));
                    content.UpdateLayout();
                    return content.DesiredSize.Height;
                }

                var mainWindow = new CryptDriveWindow(_ => null, () => []) { ThemeMode = ThemeMode.Light };
                try
                {
                    // 1. Worst-case BuildVaultSettingsWindow: index=1 ("いちばん上に移す") + Dokan installed + OpenUsbDriveButton ("Z: を開く") + RemoveVaultButton.
                    //    Subfolder-only DeleteVaultButton and "「PlainDrive」フォルダーへ移す" are permanently removed.
                    var settingsWin = mainWindow.BuildVaultSettingsWindow(secondVault.Id);
                    Assert.NotNull(settingsWin);
                    var openUsb = FindByAutomationId<Button>(settingsWin!, "OpenUsbDriveButton");
                    var removeBtn = FindByAutomationId<Button>(settingsWin!, "RemoveVaultButton");
                    Assert.NotNull(openUsb);
                    Assert.NotNull(removeBtn);
                    Assert.Null(FindByAutomationId<Button>(settingsWin!, "DeleteVaultButton"));
                    Assert.Equal("Z: を開く", openUsb!.Content as string);
                    Assert.Equal(new Thickness(10, 4, 10, 4), openUsb.Padding);
                    Assert.NotNull(FindButtonByText(settingsWin!, "いちばん上に移す"));
                    Assert.Null(FindButtonByText(settingsWin!, $"「{VaultCatalog.CloudFolderName}」フォルダーへ移す"));

                    var settingsHeight = MeasureDialogHeight(settingsWin!, CryptDriveWindow.VaultSettingsWidth);
                    output.WriteLine($"Measured BuildVaultSettingsWindow (worst-case) height: {settingsHeight:0.##} DIP");
                    Assert.True(settingsHeight <= 620.0, $"BuildVaultSettingsWindow worst-case height {settingsHeight:0.##} DIP exceeded 620 DIP (4K 300% MaxHeight is ~624 DIP).");
                    mainWindow.CloseVaultSettingsForTesting();

                    // 2. BuildAddVaultWindow (1 signed-in account + Dokan installed, and 2 accounts worst-case).
                    var addWin = mainWindow.BuildAddVaultWindow();
                    try
                    {
                        var addHeight = MeasureDialogHeight(addWin, CryptDriveWindow.AddVaultDialogWidth);
                        output.WriteLine($"Measured BuildAddVaultWindow (1 account + Dokan) height: {addHeight:0.##} DIP");
                        Assert.True(addHeight <= 620.0, $"BuildAddVaultWindow (1 account) height {addHeight:0.##} DIP exceeded 620 DIP (4K 300% MaxHeight is ~624 DIP).");
                    }
                    finally
                    {
                        addWin.Close();
                    }

                    var twoAccounts = Google.GoogleAccountRegistry.Simulating("someone@example.com");
                    twoAccounts.AddForTesting("second@example.com");
                    Google.GoogleAccounts.ForTesting.Value = twoAccounts;
                    var addWin2 = mainWindow.BuildAddVaultWindow();
                    try
                    {
                        var addHeight2 = MeasureDialogHeight(addWin2, CryptDriveWindow.AddVaultDialogWidth);
                        output.WriteLine($"Measured BuildAddVaultWindow (2 accounts + Dokan) height: {addHeight2:0.##} DIP");
                        Assert.True(addHeight2 <= 620.0, $"BuildAddVaultWindow (2 accounts) height {addHeight2:0.##} DIP exceeded 620 DIP (4K 300% MaxHeight is ~624 DIP).");
                    }
                    finally
                    {
                        addWin2.Close();
                    }
                }
                finally
                {
                    mainWindow.AllowClose = true;
                    mainWindow.Close();
                }
            });
        }
        finally
        {
            Google.GoogleAccounts.ForTesting.Value = prevAccounts;
            DokanUsbDriveProvider.MountedLettersForTesting.Value = prevMounts;
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
            StoreLicense.LicensedForTesting.Value = prevLicensed;
            Google.GoogleAccount.SignedInForTesting.Value = prevSignedIn;
            AppSettings.PathForTesting.Value = prevSettings;
            Loc.SetForTesting(Loc.Source);
        }
    }

    [Fact]
    public async Task WithTimeoutHeartbeatAsync_fast_path_and_async_exception_propagation()
    {
        var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedFile("sync.txt", "fast"u8.ToArray(), "id-sync");
        backend.SeedFile("async.txt", "slow-data"u8.ToArray(), "id-async");
        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "HeartbeatFastPath", cts.Token);

        // Synchronous/cached completion fast-path: ReadFile (completed Task), WriteFile (RAM), FindFiles (cached).
        var findInfo = new FakeFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var listed, findInfo));
        Assert.Contains(listed, f => f.FileName == "sync.txt");

        var readInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\sync.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
        var buf = new byte[4];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\sync.txt", buf, out var readLen, 0, readInfo));
        Assert.Equal(4, readLen);
        Assert.Equal("fast", Encoding.UTF8.GetString(buf));
        ops.Cleanup("\\sync.txt", readInfo);
        ops.CloseFile("\\sync.txt", readInfo);

        var writeInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\ram.txt", DokanFileAccess.GenericWrite, FileShare.Read, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, writeInfo));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\ram.txt", "abc"u8.ToArray(), out var written, 0, writeInfo));
        Assert.Equal(3, written);
        ops.Cleanup("\\ram.txt", writeInfo);
        ops.CloseFile("\\ram.txt", writeInfo);

        // True async completion path (Task yields) completes and propagates IOException & StorageConflictException accurately.
        backend.AsyncDelayMs = 25;
        var asyncReadInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\async.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, asyncReadInfo));
        var asyncBuf = new byte[9];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\async.txt", asyncBuf, out var asyncLen, 0, asyncReadInfo));
        Assert.Equal(9, asyncLen);
        Assert.Equal("slow-data", Encoding.UTF8.GetString(asyncBuf));
        ops.Cleanup("\\async.txt", asyncReadInfo);
        ops.CloseFile("\\async.txt", asyncReadInfo);

        backend.ThrowOnSetModified = new StorageConflictException("async.txt", "conflict");
        var tsInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\async.txt", DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, tsInfo));
        Assert.Equal(DokanResult.SharingViolation, ops.SetFileTime("\\async.txt", null, null, new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc), tsInfo));

        backend.ThrowOnSetModified = new IOException("transient-io");
        Assert.Equal(DokanResult.Error, ops.SetFileTime("\\async.txt", null, null, new DateTime(2025, 1, 2, 3, 4, 6, DateTimeKind.Utc), tsInfo));
        ops.Cleanup("\\async.txt", tsInfo);
        ops.CloseFile("\\async.txt", tsInfo);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task MoveFile_updates_dirCache_in_place_for_same_folder_case_only_and_cross_folder_moves()
    {
        var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedFile("a.txt", "alpha"u8.ToArray(), "id-a");
        backend.SeedFile("foo.txt", "case"u8.ToArray(), "id-foo");
        backend.SeedDir("DirA");
        backend.SeedDir("DirB");
        backend.SeedFile("DirA/a.txt", "cross"u8.ToArray(), "id-cross");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "MoveCacheInPlace", cts.Token);

        // Prime root, DirA, DirB caches.
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out _, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\DirA", out _, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\DirB", out _, new FakeFileInfo { IsDirectory = true }));
        var baselineListCalls = ops.DirectoryListCalls;

        // 1. Same-folder rename (a.txt -> b.txt): +0 DirectoryListCalls on immediate FindFiles.
        var h1 = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\a.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h1));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\a.txt", "\\b.txt", replace: false, h1));
        ops.Cleanup("\\b.txt", h1);
        ops.CloseFile("\\b.txt", h1);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var rootAfterRename, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(baselineListCalls, ops.DirectoryListCalls);
        Assert.Contains(rootAfterRename, f => f.FileName == "b.txt");
        Assert.DoesNotContain(rootAfterRename, f => f.FileName == "a.txt");

        // 2. Case-only rename (foo.txt -> FOO.txt): +0 DirectoryListCalls AND exact new casing "FOO.txt" (not stale "foo.txt").
        var h2 = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\foo.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h2));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\foo.txt", "\\FOO.txt", replace: false, h2));
        ops.Cleanup("\\FOO.txt", h2);
        ops.CloseFile("\\FOO.txt", h2);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\", out var rootAfterCaseRename, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(baselineListCalls, ops.DirectoryListCalls);
        Assert.Contains(rootAfterCaseRename, f => string.Equals(f.FileName, "FOO.txt", StringComparison.Ordinal));
        Assert.DoesNotContain(rootAfterCaseRename, f => string.Equals(f.FileName, "foo.txt", StringComparison.Ordinal));

        // 3. Cross-folder move (DirA/a.txt -> DirB/b.txt): +0 DirectoryListCalls on both DirA and DirB.
        var h3 = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\DirA\\a.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, h3));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\DirA\\a.txt", "\\DirB\\b.txt", replace: false, h3));
        ops.Cleanup("\\DirB\\b.txt", h3);
        ops.CloseFile("\\DirB\\b.txt", h3);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\DirA", out var dirAAfter, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\DirB", out var dirBAfter, new FakeFileInfo { IsDirectory = true }));
        Assert.Equal(baselineListCalls, ops.DirectoryListCalls);
        Assert.Empty(dirAAfter);
        Assert.Single(dirBAfter, f => f.FileName == "b.txt");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task CaseDifferingSiblingFolders_and_PeerHandle_ObjectId_isolation()
    {
        var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedDir("Foo");
        backend.SeedDir("foo");
        backend.SeedFile("Foo/committed.txt", "from-Foo"u8.ToArray(), "id-foo-committed");
        backend.SeedFile("foo/stay.txt", "stay-in-lower"u8.ToArray(), "id-lower-stay");
        backend.SeedFile("foo/existing.txt", "old-lower"u8.ToArray(), "id-lower-existing");
        backend.SeedFile("Report.txt", "upper-report"u8.ToArray(), "id1");
        backend.SeedFile("report.txt", "lower-report"u8.ToArray(), "id2");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "SiblingIsolation", cts.Token);

        // 1. Active write in foo/active.txt must NOT ghost into FindFiles("\\Foo").
        var activeLower = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\foo\\active.txt", DokanFileAccess.GenericWrite, FileShare.Read, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, activeLower));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\foo\\active.txt", "in-flight"u8.ToArray(), out _, 0, activeLower));

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Foo", out var upperList, new FakeFileInfo { IsDirectory = true }));
        Assert.DoesNotContain(upperList, f => string.Equals(f.FileName, "active.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\foo", out var lowerList, new FakeFileInfo { IsDirectory = true }));
        Assert.Contains(lowerList, f => string.Equals(f.FileName, "active.txt", StringComparison.Ordinal));
        ops.Cleanup("\\foo\\active.txt", activeLower);
        ops.CloseFile("\\foo\\active.txt", activeLower);

        // 2. Committed move Foo/committed.txt -> foo/committed.txt is NOT caseOnly and moves across sibling folders.
        var moveCommitted = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\Foo\\committed.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, moveCommitted));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\Foo\\committed.txt", "\\foo\\committed.txt", replace: false, moveCommitted));
        ops.Cleanup("\\foo\\committed.txt", moveCommitted);
        ops.CloseFile("\\foo\\committed.txt", moveCommitted);

        Assert.Equal(DokanResult.Success, ops.FindFiles("\\Foo", out var upperAfterCommitted, new FakeFileInfo { IsDirectory = true }));
        Assert.DoesNotContain(upperAfterCommitted, f => f.FileName == "committed.txt");
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\foo", out var lowerAfterCommitted, new FakeFileInfo { IsDirectory = true }));
        Assert.Contains(lowerAfterCommitted, f => f.FileName == "committed.txt");

        // 3. Uncommitted ownedUncommitted move Foo/u.txt -> foo/u.txt (non-replace) AND Foo/existing.txt -> foo/existing.txt (replace: true)
        //    must NOT be treated as caseOnly and must NOT self-collide with SharingViolation.
        var uncommMove = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\Foo\\u.txt", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.Read | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, uncommMove));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Foo\\u.txt", "uncommitted-move"u8.ToArray(), out _, 0, uncommMove));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\Foo\\u.txt", "\\foo\\u.txt", replace: false, uncommMove));
        ops.Cleanup("\\foo\\u.txt", uncommMove);
        ops.CloseFile("\\foo\\u.txt", uncommMove);
        Assert.Null(await backend.CurrentFileAsync("Foo/u.txt"));
        Assert.NotNull(await backend.CurrentFileAsync("foo/u.txt"));

        var uncommReplace = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\Foo\\existing.txt", DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.Read | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, uncommReplace));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\Foo\\existing.txt", "replaced-lower-content"u8.ToArray(), out _, 0, uncommReplace));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\Foo\\existing.txt", "\\foo\\existing.txt", replace: true, uncommReplace));
        ops.Cleanup("\\foo\\existing.txt", uncommReplace);
        ops.CloseFile("\\foo\\existing.txt", uncommReplace);
        Assert.Null(await backend.CurrentFileAsync("Foo/existing.txt"));
        Assert.Equal("replaced-lower-content", Encoding.UTF8.GetString(backend.ReadBytes("foo/existing.txt")));

        // 4. Moving folder Foo -> Bar must NOT rewrite an open handle inside sibling folder foo/stay.txt.
        var stayHandle = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\foo\\stay.txt", DokanFileAccess.ReadAttributes | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, stayHandle));
        var moveDirHandle = new FakeFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\Foo", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, moveDirHandle));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\Foo", "\\Bar", replace: false, moveDirHandle));
        ops.Cleanup("\\Bar", moveDirHandle);
        ops.CloseFile("\\Bar", moveDirHandle);

        var stayTs = new DateTime(2025, 8, 9, 10, 11, 12, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\foo\\stay.txt", null, null, stayTs, stayHandle));
        ops.Cleanup("\\foo\\stay.txt", stayHandle);
        ops.CloseFile("\\foo\\stay.txt", stayHandle);
        Assert.Equal(stayTs, (await backend.CurrentFileAsync("foo/stay.txt"))!.ModifiedUtc.UtcDateTime);

        // 5. Peer-handle ObjectId isolation for Report.txt (id1) vs report.txt (id2):
        //    Open attribute-only handle on Report.txt (id1).
        var upperAttrHandle = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\Report.txt", DokanFileAccess.ReadAttributes | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, upperAttrHandle));
        Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\Report.txt", out var upperInfoBefore, upperAttrHandle));
        Assert.Equal("upper-report".Length, upperInfoBefore.Length);

        // 5a. Write & commit report.txt (id2) while upperAttrHandle (id1) is open; also call SetFileTime on Report.txt while report.txt is dirty!
        var lowerWriter = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\report.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.WriteAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, lowerWriter));
        var lowerNewBytes = "lower-report-new-longer-payload"u8.ToArray();
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\report.txt", lowerNewBytes, out _, 0, lowerWriter));

        // SetFileTime on Report.txt (id1) during active write of report.txt (id2) must update id1 directly, NOT delegate to id2!
        var upperTs = new DateTime(2024, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\Report.txt", null, null, upperTs, upperAttrHandle));
        Assert.Equal(upperTs, (await backend.CurrentFileAsync("Report.txt"))!.ModifiedUtc.UtcDateTime);

        var lowerTs = new DateTime(2025, 11, 12, 13, 14, 15, DateTimeKind.Utc);
        Assert.Equal(DokanResult.Success, ops.SetFileTime("\\report.txt", null, null, lowerTs, lowerWriter));
        ops.Cleanup("\\report.txt", lowerWriter);
        ops.CloseFile("\\report.txt", lowerWriter);

        // upperAttrHandle (id1) must NOT have been mutated by report.txt (id2)'s commit or SetFileTime!
        Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\Report.txt", out var upperInfoAfterWrite, upperAttrHandle));
        Assert.Equal("Report.txt", upperInfoAfterWrite.FileName);
        Assert.Equal("upper-report".Length, upperInfoAfterWrite.Length);
        Assert.Equal(upperTs, upperInfoAfterWrite.LastWriteTime);

        // 5b. Move report.txt (id2) -> report-moved.txt; upperAttrHandle (id1) must stay bound to Report.txt!
        var lowerMove = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\report.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, lowerMove));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\report.txt", "\\report-moved.txt", replace: false, lowerMove));
        ops.Cleanup("\\report-moved.txt", lowerMove);
        ops.CloseFile("\\report-moved.txt", lowerMove);

        Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\Report.txt", out var upperInfoAfterMove, upperAttrHandle));
        Assert.Equal("Report.txt", upperInfoAfterMove.FileName);
        Assert.Equal("upper-report".Length, upperInfoAfterMove.Length);

        ops.Cleanup("\\Report.txt", upperAttrHandle);
        ops.CloseFile("\\Report.txt", upperAttrHandle);
    }

    [Fact]
    public async Task CaseCollision_third_casing_lookup_uncommitted_case_replace_and_handleless_DeleteFile_canonical_parent_check()
    {
        var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedFile("Report.txt", "UPPER"u8.ToArray(), objectId: "id-upper");
        backend.SeedFile("report.txt", "lower"u8.ToArray(), objectId: "id-lower");
        backend.SeedDir("Foo");
        backend.SeedFile("Foo/x.txt", "foo-upper"u8.ToArray(), objectId: "id-foo-x");
        backend.SeedDir("foo");
        backend.SeedFile("foo/y.txt", "foo-lower"u8.ToArray(), objectId: "id-foo-y");
        backend.SeedDir("CaseDir");
        backend.SeedDir("CanonDir");
        backend.SeedFile("CanonDir/busy.txt", "busy-init"u8.ToArray(), objectId: "id-busy");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "CaseRound2", cts.Token);

        // 1. Third-casing lookup in HasCaseCollision directory must return FileNotFound / PathNotFound without touching siblings.
        var thirdFile = new FakeFileInfo();
        Assert.Equal(DokanResult.FileNotFound, ops.CreateFile("\\Report.TXT", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, thirdFile));
        Assert.Equal(DokanResult.FileNotFound, ops.DeleteFile("\\Report.TXT", new FakeFileInfo()));

        var thirdDirChild = new FakeFileInfo();
        Assert.Equal(DokanResult.PathNotFound, ops.CreateFile("\\FOO\\x.txt", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, thirdDirChild));

        Assert.Equal("UPPER"u8.ToArray(), backend.ReadBytes("Report.txt"));
        Assert.Equal("lower"u8.ToArray(), backend.ReadBytes("report.txt"));

        // 2. Uncommitted CreateNew("CaseDir/Draft.txt") alongside committed sibling "CaseDir/draft.txt":
        //    - third casing "DRAFT.TXT" -> FileNotFound
        //    - exact casing "draft.txt" -> resolves committed sibling
        //    - MoveFile(Draft.txt -> draft.txt, replace: false) -> AlreadyExists
        //    - MoveFile(Draft.txt -> draft.txt, replace: true) -> commits over draft.txt and refreshes _activeWrites key
        var draft = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CaseDir\\Draft.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, draft));
        var draftBytes = "draft-new-payload"u8.ToArray();
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\CaseDir\\Draft.txt", draftBytes, out _, 0, draft));

        backend.SeedFile("CaseDir/draft.txt", "existing-lower"u8.ToArray(), objectId: "id-case-lower");
        ops.InvalidateDirectory("CaseDir");

        Assert.Equal(DokanResult.FileNotFound, ops.CreateFile("\\CaseDir\\DRAFT.TXT", DokanFileAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));
        Assert.Equal(DokanResult.SharingViolation, ops.CreateFile("\\CaseDir\\DRAFT.TXT", DokanFileAccess.ReadData, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, new FakeFileInfo()));

        var exactLowerInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CaseDir\\draft.txt", DokanFileAccess.ReadAttributes, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, exactLowerInfo));
        Assert.Equal(DokanResult.Success, ops.GetFileInformation("\\CaseDir\\draft.txt", out var lowerFi, exactLowerInfo));
        Assert.Equal("existing-lower".Length, lowerFi.Length);
        ops.Cleanup("\\CaseDir\\draft.txt", exactLowerInfo);
        ops.CloseFile("\\CaseDir\\draft.txt", exactLowerInfo);

        Assert.Equal(DokanResult.AlreadyExists, ops.MoveFile("\\CaseDir\\Draft.txt", "\\CaseDir\\draft.txt", replace: false, draft));
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\CaseDir\\Draft.txt", "\\CaseDir\\draft.txt", replace: true, draft));
        Assert.Equal(draftBytes, backend.ReadBytes("CaseDir/draft.txt"));

        ops.Cleanup("\\CaseDir\\draft.txt", draft);
        ops.CloseFile("\\CaseDir\\draft.txt", draft);
        Assert.Equal(draftBytes, backend.ReadBytes("CaseDir/draft.txt"));
        Assert.Null(await backend.CurrentFileAsync("CaseDir/Draft.txt"));

        // 3. Handleless DeleteFile("\\canondir\\busy.txt") and "\\canondir\\uncommitted.txt" with non-canonical parent casing
        //    must return SharingViolation while CanonDir/* has an active write.
        var busyWriter = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CanonDir\\busy.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, busyWriter));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\CanonDir\\busy.txt", "busy-dirty"u8.ToArray(), out _, 0, busyWriter));

        var uncommitted = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CanonDir\\uncommitted.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, uncommitted));

        Assert.Equal(DokanResult.SharingViolation, ops.DeleteFile("\\canondir\\busy.txt", new FakeFileInfo()));
        Assert.Equal(DokanResult.SharingViolation, ops.DeleteFile("\\canondir\\uncommitted.txt", new FakeFileInfo()));

        ops.Cleanup("\\CanonDir\\uncommitted.txt", uncommitted);
        ops.CloseFile("\\CanonDir\\uncommitted.txt", uncommitted);
        ops.Cleanup("\\CanonDir\\busy.txt", busyWriter);
        ops.CloseFile("\\CanonDir\\busy.txt", busyWriter);
    }

    [Fact]
    public async Task Round3_Uncommitted_CreateNew_does_not_hide_or_block_committed_case_differing_sibling()
    {
        var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedDir("CaseDir");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "CaseRound3", cts.Token);

        // Create uncommitted dirty "CaseDir/Draft.txt" (!ExistedInVault).
        var draft = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CaseDir\\Draft.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.CreateNew, FileOptions.None, FileAttributes.Normal, draft));
        var draftBytes = "new-upper-draft"u8.ToArray();
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\CaseDir\\Draft.txt", draftBytes, out _, 0, draft));

        // Seed a single committed sibling "CaseDir/draft.txt" so dir.HasCaseCollision == false.
        var committedLowerBytes = "committed-lower-bytes"u8.ToArray();
        backend.SeedFile("CaseDir/draft.txt", committedLowerBytes, objectId: "id-lower-sibling");
        ops.InvalidateDirectory("CaseDir");

        // 1. FindFiles("\\CaseDir") must list BOTH uncommitted Draft.txt and committed draft.txt.
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\CaseDir", out var listed, new FakeFileInfo { IsDirectory = true }));
        Assert.Contains(listed, f => f.FileName == "Draft.txt" && f.Length == draftBytes.Length);
        Assert.Contains(listed, f => f.FileName == "draft.txt" && f.Length == committedLowerBytes.Length);

        // 2. Reading committed sibling "\\CaseDir\\draft.txt" must succeed with its bytes (no SharingViolation).
        var readLower = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CaseDir\\draft.txt", DokanFileAccess.GenericRead, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, readLower));
        var readBuf = new byte[committedLowerBytes.Length];
        Assert.Equal(DokanResult.Success, ops.ReadFile("\\CaseDir\\draft.txt", readBuf, out var bytesRead, 0, readLower));
        Assert.Equal(committedLowerBytes.Length, bytesRead);
        Assert.Equal(committedLowerBytes, readBuf);
        ops.Cleanup("\\CaseDir\\draft.txt", readLower);
        ops.CloseFile("\\CaseDir\\draft.txt", readLower);

        // 3. Writing committed sibling "\\CaseDir\\draft.txt" must succeed concurrently alongside dirty Draft.txt.
        var writeLower = new FakeFileInfo();
        var updatedLowerBytes = "updated-lower-bytes"u8.ToArray();
        Assert.Equal(DokanResult.AlreadyExists, ops.CreateFile("\\CaseDir\\draft.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Create, FileOptions.None, FileAttributes.Normal, writeLower));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\CaseDir\\draft.txt", updatedLowerBytes, out _, 0, writeLower));
        ops.Cleanup("\\CaseDir\\draft.txt", writeLower);
        ops.CloseFile("\\CaseDir\\draft.txt", writeLower);
        Assert.Equal(updatedLowerBytes, backend.ReadBytes("CaseDir/draft.txt"));

        // 4. Handleless DeleteFile and Cleanup(DeletePending) on "\\CaseDir\\draft.txt" must succeed while Draft.txt remains dirty.
        Assert.Equal(DokanResult.Success, ops.DeleteFile("\\CaseDir\\draft.txt", new FakeFileInfo()));
        var deleteLower = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile("\\CaseDir\\draft.txt", DokanFileAccess.Delete | DokanFileAccess.ReadAttributes, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, deleteLower));
        Assert.Equal(DokanResult.Success, ops.DeleteFile("\\CaseDir\\draft.txt", deleteLower));
        deleteLower.DeletePending = true;
        ops.Cleanup("\\CaseDir\\draft.txt", deleteLower);
        ops.CloseFile("\\CaseDir\\draft.txt", deleteLower);
        Assert.Null(await backend.CurrentFileAsync("CaseDir/draft.txt"));

        // 5. Moving a committed case-differing sibling away succeeds while Draft.txt remains dirty,
        //    and moving back onto the now-absent case-colliding name is properly rejected with SharingViolation.
        backend.SeedFile("CaseDir/draft.txt", "move-sibling"u8.ToArray(), objectId: "id-move-sibling");
        ops.InvalidateDirectory("CaseDir");
        Assert.Equal(DokanResult.Success, ops.MoveFile("\\CaseDir\\draft.txt", "\\CaseDir\\draft-moved.txt", replace: false, new FakeFileInfo()));
        Assert.Equal("move-sibling"u8.ToArray(), backend.ReadBytes("CaseDir/draft-moved.txt"));
        Assert.Equal(DokanResult.SharingViolation, ops.MoveFile("\\CaseDir\\draft-moved.txt", "\\CaseDir\\draft.txt", replace: false, new FakeFileInfo()));

        // Clean up moved sibling so step 6 checks Draft.txt alone.
        await backend.DeleteAsync("CaseDir/draft-moved.txt");
        ops.InvalidateDirectory("CaseDir");

        // Uncommitted Draft.txt commits cleanly afterwards.
        ops.Cleanup("\\CaseDir\\Draft.txt", draft);
        ops.CloseFile("\\CaseDir\\Draft.txt", draft);
        Assert.Equal(draftBytes, backend.ReadBytes("CaseDir/Draft.txt"));

        // 6. Active write overwriting existing "CaseDir/Draft.txt" must still suppress its own stale dir entry (no duplicates).
        var overwriteDraft = new FakeFileInfo();
        var v2Bytes = "draft-v2-longer-bytes"u8.ToArray();
        Assert.Equal(DokanResult.AlreadyExists, ops.CreateFile("\\CaseDir\\draft.txt", DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Create, FileOptions.None, FileAttributes.Normal, overwriteDraft));
        Assert.Equal(DokanResult.Success, ops.WriteFile("\\CaseDir\\draft.txt", v2Bytes, out _, 0, overwriteDraft));
        Assert.Equal(DokanResult.Success, ops.FindFiles("\\CaseDir", out var listedOverwrite, new FakeFileInfo { IsDirectory = true }));
        var singleDraft = Assert.Single(listedOverwrite);
        Assert.Equal("Draft.txt", singleDraft.FileName);
        Assert.Equal(v2Bytes.Length, singleDraft.Length);
        ops.Cleanup("\\CaseDir\\draft.txt", overwriteDraft);
        ops.CloseFile("\\CaseDir\\draft.txt", overwriteDraft);
    }

    private sealed class CaseSensitiveMemoryVaultBackend : IVaultBackend
    {
        private sealed class Node
        {
            public required string Path;
            public required bool IsDirectory;
            public required string ObjectId;
            public byte[] Content = [];
            public DateTimeOffset ModifiedUtc = DateTimeOffset.UtcNow;
            public long Version = 1;
            public VaultEntry ToEntry() => new(Path, IsDirectory, IsDirectory ? 0 : Content.Length, ModifiedUtc, IsDirectory ? null : $"v:{ObjectId}:{Version}", ObjectId);
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
        private int _nextId;

        public VaultIndex Index { get; } = new();
        public int AsyncDelayMs { get; set; }
        public Exception? ThrowOnSetModified { get; set; }

        public void SeedDir(string path)
        {
            lock (_gate)
            {
                var node = new Node { Path = path, IsDirectory = true, ObjectId = $"dir-{Interlocked.Increment(ref _nextId)}" };
                _nodes[path] = node;
                Index.Entries[path] = node.ToEntry();
            }
        }

        public void SeedFile(string path, byte[] content, string? objectId = null)
        {
            lock (_gate)
            {
                var node = new Node { Path = path, IsDirectory = false, ObjectId = objectId ?? $"file-{Interlocked.Increment(ref _nextId)}", Content = content.ToArray() };
                _nodes[path] = node;
                Index.Entries[path] = node.ToEntry();
            }
        }

        public byte[] ReadBytes(string path)
        {
            lock (_gate) return _nodes[path].Content.ToArray();
        }

        private async Task DelayIfNeededAsync(CancellationToken ct)
        {
            if (AsyncDelayMs > 0) await Task.Delay(AsyncDelayMs, ct).ConfigureAwait(false);
        }

        private static string ParentOf(string p)
        {
            var s = p.LastIndexOf('/');
            return s < 0 ? "" : p[..s];
        }

        public async Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var dir = DriveNameCodec.NormalizePath(directory);
            lock (_gate)
            {
                return _nodes.Values
                    .Where(n => string.Equals(ParentOf(n.Path), dir, StringComparison.Ordinal))
                    .OrderBy(n => n.Path, StringComparer.Ordinal)
                    .Select(n => n.ToEntry())
                    .ToList();
            }
        }

        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken cancellationToken = default) =>
            OpenReadAsync(vaultPath, expectedSize, null, cancellationToken);

        public async Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            byte[] snap;
            lock (_gate)
            {
                if (!_nodes.TryGetValue(norm, out var node) || node.IsDirectory)
                    throw new FileNotFoundException(norm);
                if (node.Content.Length != expectedSize || (!string.IsNullOrEmpty(expectedVersion) && node.ToEntry().Revision != expectedVersion))
                    throw new StorageFileChangedException(norm);
                snap = node.Content.ToArray();
            }
            return new VaultReadHandle((offset, dest, ct) =>
            {
                if (offset < 0 || offset >= snap.Length || dest.Length == 0) return Task.FromResult(0);
                var count = (int)Math.Min(dest.Length, snap.Length - offset);
                snap.AsSpan((int)offset, count).CopyTo(dest.Span);
                return Task.FromResult(count);
            });
        }

        public async Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(norm, out var node) || node.IsDirectory) throw new FileNotFoundException(norm);
                if (offset < 0 || offset >= node.Content.Length || destination.Length == 0) return 0;
                var count = (int)Math.Min(destination.Length, node.Content.Length - offset);
                node.Content.AsSpan((int)offset, count).CopyTo(destination.Span);
                return count;
            }
        }

        public async Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            byte[] data;
            lock (_gate) data = _nodes[DriveNameCodec.NormalizePath(vaultPath)].Content.ToArray();
            await destination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }

        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken cancellationToken = default) =>
            PutVersionEntryAsync(vaultPath, plaintext, null, null, cancellationToken);

        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken cancellationToken = default) =>
            PutVersionEntryAsync(vaultPath, plaintext, expected, null, cancellationToken);

        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default) =>
            PutVersionEntryAsync(vaultPath, plaintext, expected, modifiedUtc, cancellationToken);

        public async Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            using var ms = new MemoryStream();
            await plaintext.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            var bytes = ms.ToArray();
            lock (_gate)
            {
                if (_nodes.TryGetValue(norm, out var existing))
                {
                    if (expected is not null && !string.IsNullOrEmpty(expected.Revision) && existing.ToEntry().Revision != expected.Revision)
                        throw new StorageConflictException(norm, "version mismatch");
                    existing.Content = bytes;
                    existing.Version++;
                    existing.ModifiedUtc = modifiedUtc is { } m ? new DateTimeOffset(DateTime.SpecifyKind(m, DateTimeKind.Utc)) : DateTimeOffset.UtcNow;
                    var entry = existing.ToEntry();
                    Index.Entries[norm] = entry;
                    return entry;
                }
                var node = new Node
                {
                    Path = norm,
                    IsDirectory = false,
                    ObjectId = $"file-{Interlocked.Increment(ref _nextId)}",
                    Content = bytes,
                    ModifiedUtc = modifiedUtc is { } mt ? new DateTimeOffset(DateTime.SpecifyKind(mt, DateTimeKind.Utc)) : DateTimeOffset.UtcNow
                };
                _nodes[norm] = node;
                var created = node.ToEntry();
                Index.Entries[norm] = created;
                return created;
            }
        }

        public async Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            if (ThrowOnSetModified is { } err) throw err;
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(norm, out var node) || node.IsDirectory)
                    throw new FileNotFoundException(norm);
                if (!string.IsNullOrEmpty(expectedVersion) && node.ToEntry().Revision != expectedVersion)
                    throw new StorageConflictException(norm, "version mismatch");
                node.ModifiedUtc = new DateTimeOffset(DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc));
                node.Version++;
                var entry = node.ToEntry();
                Index.Entries[norm] = entry;
                return entry;
            }
        }

        public async Task AddDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            SeedDir(DriveNameCodec.NormalizePath(vaultPath));
        }

        public async Task DeleteAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
            {
                _nodes.Remove(norm);
                Index.Entries.TryRemove(norm, out _);
            }
        }

        public async Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(norm, out var node)) return true;
                if (!string.IsNullOrEmpty(expectedVersion) && node.ToEntry().Revision != expectedVersion) return false;
                _nodes.Remove(norm);
                Index.Entries.TryRemove(norm, out _);
                return true;
            }
        }

        public Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, CancellationToken cancellationToken = default) =>
            DeleteEmptyDirectoryAsync(vaultPath, expectedObjectId: null, cancellationToken);

        public async Task<bool> DeleteEmptyDirectoryAsync(string vaultPath, string? expectedObjectId, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(norm, out var node) || !node.IsDirectory) return false;
                if (!string.IsNullOrEmpty(expectedObjectId) && !string.Equals(node.ObjectId, expectedObjectId, StringComparison.Ordinal)) return false;
                if (_nodes.Keys.Any(k => k.StartsWith(norm + "/", StringComparison.Ordinal))) return false;
                _nodes.Remove(norm);
                Index.Entries.TryRemove(norm, out _);
                return true;
            }
        }

        public Task<string?> DirectoryObjectIdAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate)
                return Task.FromResult(_nodes.TryGetValue(norm, out var node) && node.IsDirectory ? node.ObjectId : null);
        }

        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) =>
            MoveAsync(oldPath, newPath, expectedSourceObjectId: null, expectedSourceVersion: null, cancellationToken);

        public async Task<bool> MoveAsync(string oldPath, string newPath, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var oldNorm = DriveNameCodec.NormalizePath(oldPath);
            var newNorm = DriveNameCodec.NormalizePath(newPath);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(oldNorm, out var node)) return false;
                if (!string.IsNullOrEmpty(expectedSourceObjectId) && !string.Equals(node.ObjectId, expectedSourceObjectId, StringComparison.Ordinal)) return false;
                if (!node.IsDirectory && !string.IsNullOrEmpty(expectedSourceVersion) && !string.Equals(node.ToEntry().Revision, expectedSourceVersion, StringComparison.Ordinal)) return false;
                _nodes.Remove(oldNorm);
                Index.Entries.TryRemove(oldNorm, out _);
                node.Path = newNorm;
                _nodes[newNorm] = node;
                Index.Entries[newNorm] = node.ToEntry();
                if (node.IsDirectory)
                {
                    var oldPrefix = oldNorm + "/";
                    foreach (var key in _nodes.Keys.Where(k => k.StartsWith(oldPrefix, StringComparison.Ordinal)).ToArray())
                    {
                        var child = _nodes[key];
                        _nodes.Remove(key);
                        Index.Entries.TryRemove(key, out _);
                        child.Path = newNorm + key[oldNorm.Length..];
                        _nodes[child.Path] = child;
                        Index.Entries[child.Path] = child.ToEntry();
                    }
                }
                return true;
            }
        }

        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken cancellationToken = default) =>
            ReplaceAsync(source, target, expectedVersion, expectedSourceObjectId: null, expectedSourceVersion: null, cancellationToken);

        public async Task<bool> ReplaceAsync(string source, string target, string expectedVersion, string? expectedSourceObjectId, string? expectedSourceVersion, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var srcNorm = DriveNameCodec.NormalizePath(source);
            var dstNorm = DriveNameCodec.NormalizePath(target);
            lock (_gate)
            {
                if (!_nodes.TryGetValue(srcNorm, out var src) || !_nodes.TryGetValue(dstNorm, out var dst)) return false;
                if (!string.IsNullOrEmpty(expectedVersion) && dst.ToEntry().Revision != expectedVersion) return false;
                if (!string.IsNullOrEmpty(expectedSourceObjectId) && !string.Equals(src.ObjectId, expectedSourceObjectId, StringComparison.Ordinal)) return false;
                if (!string.IsNullOrEmpty(expectedSourceVersion) && !string.Equals(src.ToEntry().Revision, expectedSourceVersion, StringComparison.Ordinal)) return false;
                _nodes.Remove(srcNorm);
                Index.Entries.TryRemove(srcNorm, out _);
                src.Path = dstNorm;
                _nodes[dstNorm] = src;
                Index.Entries[dstNorm] = src.ToEntry();
                return true;
            }
        }

        public async Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken cancellationToken = default)
        {
            await DelayIfNeededAsync(cancellationToken).ConfigureAwait(false);
            var norm = DriveNameCodec.NormalizePath(vaultPath);
            lock (_gate) return _nodes.TryGetValue(norm, out var node) && !node.IsDirectory ? node.ToEntry() : null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task DeepAudit_IsUsbTransitionOnly_DefersExplorerToUsbWhenUnsentLocalEditsExist()
    {
        var prevDriver = DokanUsbDriveProvider.DriverInstalledForTesting.Value;
        try
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = true;
            var syncDir = Directory.CreateDirectory(Path.Combine(_root, "usb-defer-sync")).FullName;
            File.WriteAllText(Path.Combine(syncDir, "unsent.txt"), "local unsent edit");

            var runningVault = new VaultProfile
            {
                Id = "v-usb-defer",
                Name = "My Drive",
                EncryptedFolder = "googledrive:root",
                ExplorerSync = true,
                SyncFolder = syncDir,
                UsbDriveMount = false,
                UsbDriveLetter = ""
            };
            var nextVault = runningVault with { UsbDriveMount = true, UsbDriveLetter = "Z" };
            var wanted = new Dictionary<string, VaultProfile> { [nextVault.Id] = nextVault };

            Assert.Equal(TrayApplication.WithoutUsbSettings(runningVault), TrayApplication.WithoutUsbSettings(nextVault));
            Assert.True(TrayApplication.IsUsbTransitionOnly(runningVault, runningVirtualUsb: false, wanted));
            Assert.True(await TrayApplication.ShouldDeferVirtualUsbTransitionAsync(runningVault, activeProvider: null));

            // Changing non-USB settings (e.g. SyncFolder) must NOT be treated as a pure USB transition.
            var movedSyncWanted = new Dictionary<string, VaultProfile>
            {
                [nextVault.Id] = nextVault with { SyncFolder = syncDir + "-other" }
            };
            Assert.False(TrayApplication.IsUsbTransitionOnly(runningVault, runningVirtualUsb: false, movedSyncWanted));
        }
        finally
        {
            DokanUsbDriveProvider.DriverInstalledForTesting.Value = prevDriver;
        }
    }

    [Fact]
    public async Task DeepAudit_DirtyWriteSession_NotifiesOnDrainAndRetainsUsbMountOnNeedsReauth()
    {
        var prevNotify = DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value;
        var prevOps = DokanUsbDriveProvider.OperationsForTesting.Value;
        try
        {
            var notifications = new List<(string Label, string Message)>();
            DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = (label, msg) => notifications.Add((label, msg));

            await using var backend = new CaseSensitiveMemoryVaultBackend();
            using var stopCts = new CancellationTokenSource();
            var ops = new VaultDokanOperations(backend, "My Drive", stopCts.Token, vaultId: "v-dirty-ram");

            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile(@"\draft.txt", DokanNet.FileAccess.GenericWrite, FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, info));
            var payload = "uncommitted RAM edits"u8.ToArray();
            Assert.Equal(DokanResult.Success, ops.WriteFile(@"\draft.txt", payload, out var written, 0, info));
            Assert.Equal(payload.Length, written);

            // Open dirty WriteSession has 0 queued PendingSaves, yet IsVaultTransferring must be true so NeedsReauth retains USB mount.
            DokanUsbDriveProvider.OperationsForTesting.Value = new Dictionary<string, VaultDokanOperations> { ["v-dirty-ram"] = ops };
            Assert.Equal(0, DokanUsbDriveProvider.PendingSaveCountFor("v-dirty-ram"));
            Assert.True(DokanUsbDriveProvider.IsVaultTransferring("v-dirty-ram"));

            var vault = new VaultProfile
            {
                Id = "v-dirty-ram",
                Name = "My Drive",
                EncryptedFolder = "googledrive:root",
                AccountEmail = "user@example.com",
                AccountSub = "sub-dirty",
                UsbDriveMount = true
            };
            var reg = new CryptDrive.Google.GoogleAccountRegistry(null, null);
            var waitingSession = reg.AddForTesting("user@example.com", sub: "sub-dirty", state: CryptDrive.Google.GoogleAccountState.NeedsReauth);
            Assert.True(TrayApplication.ShouldRetainUsbOnNeedsReauth(vault, waitingSession, reg.Sessions));
            Assert.True(Program.ShouldKeepBridgeMounted(vault, waitingSession, admitted: false, hasUsbProvider: true, sessions: reg.Sessions));

            // Draining while dirty handle is still open must NOT silently discard uncommitted RAM edits: fires SaveFailedNotification.
            await ops.DrainAndDisposeAsync();
            Assert.NotEmpty(notifications);
        }
        finally
        {
            DokanUsbDriveProvider.OperationsForTesting.Value = prevOps;
            DokanUsbDriveProvider.SaveFailedNotificationForTesting.Value = prevNotify;
        }
    }

    private sealed class NotFoundOnSubPutBackend(IVaultBackend inner) : IVaultBackend
    {
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken ct = default) => inner.ListChildrenAsync(directory, ct);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken ct = default) => inner.ListChildrenNowAsync(directory, ct);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken ct = default) => inner.OpenReadAsync(vaultPath, expectedSize, ct);
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken ct = default) => inner.ReadRangeAsync(vaultPath, offset, destination, ct);
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken ct = default) => inner.ReadFileAsync(vaultPath, destination, ct);
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken ct = default) => inner.PutFileAsync(vaultPath, plaintext, ct);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken ct = default) =>
            vaultPath.StartsWith("Sub/", StringComparison.OrdinalIgnoreCase)
                ? throw new CryptDrive.Google.DriveApiException("File not found", System.Net.HttpStatusCode.NotFound, "notFound")
                : inner.PutVersionAsync(vaultPath, plaintext, expected, ct);
        public Task<VaultEntry?> PutVersionEntryAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken ct = default, string? expectedParentFolderId = null) =>
            vaultPath.StartsWith("Sub/", StringComparison.OrdinalIgnoreCase)
                ? throw new CryptDrive.Google.DriveApiException("File not found", System.Net.HttpStatusCode.NotFound, "notFound")
                : inner.PutVersionEntryAsync(vaultPath, plaintext, expected, modifiedUtc, ct, expectedParentFolderId);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken ct = default) => inner.AddDirectoryAsync(vaultPath, ct);
        public Task DeleteAsync(string vaultPath, CancellationToken ct = default) => inner.DeleteAsync(vaultPath, ct);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken ct = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, ct);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken ct = default) => inner.MoveAsync(oldPath, newPath, ct);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken ct = default) => inner.ReplaceAsync(source, target, expectedVersion, ct);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken ct = default) => inner.CurrentFileAsync(vaultPath, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task DeepAudit_DokanStartError_RetriesNextLetter_And_404SaveRescuesToRootConflictCopy()
    {
        // 1) Real Dokany v2.3.1.1000 StartError on simultaneous Z: race retries Y: and succeeds.
        var attempts = new List<char>();
        var reserved = new HashSet<char>();
        var mounted = DokanUsbDriveProvider.MountWithFallbackCore(
            preferredLetter: "Z",
            getOccupiedMask: () => MaskFor('C'),
            reserveLetter: c => Assert.True(reserved.Add(c)),
            releaseLetter: c => reserved.Remove(c),
            mountAction: c =>
            {
                attempts.Add(c);
                if (c == 'Z')
                    throw CreateDokanExceptionForTesting(DokanStatus.StartError, "Z: raced with CryptDrive");
            });
        Assert.Equal('Y', mounted);
        Assert.Equal(['Z', 'Y'], attempts);
        Assert.Equal(['Y'], reserved.ToArray());

        // 2) HTTP 404 DriveApiException on background save rescues via fallbackToRoot conflict copy.
        await using var innerBackend = new CaseSensitiveMemoryVaultBackend();
        await innerBackend.AddDirectoryAsync("Sub");
        await using var backend = new NotFoundOnSubPutBackend(innerBackend);

        using var stopCts = new CancellationTokenSource();
        var ops = new VaultDokanOperations(backend, "My Drive", stopCts.Token, vaultId: "v-404-rescue");
        try
        {
            var info = new FakeFileInfo();
            Assert.Equal(DokanResult.Success, ops.CreateFile(@"\Sub\notes.txt", DokanNet.FileAccess.GenericWrite, FileShare.None, FileMode.Create, FileOptions.None, FileAttributes.Normal, info));
            var data = "precious-404-edit"u8.ToArray();
            Assert.Equal(DokanResult.Success, ops.WriteFile(@"\Sub\notes.txt", data, out var written, 0, info));
            Assert.Equal(data.Length, written);
            ops.Cleanup(@"\Sub\notes.txt", info);
            ops.CloseFile(@"\Sub\notes.txt", info);

            await ops.FlushPendingSavesAsync(CancellationToken.None, respectBackoff: false);
            var rootFiles = await ((IVaultBackend)innerBackend).ListChildrenNowAsync("");
            var rescued = Assert.Single(rootFiles, e => !e.IsDirectory && e.Path.StartsWith("notes", StringComparison.OrdinalIgnoreCase));
            using var ms = new MemoryStream();
            await innerBackend.ReadFileAsync(rescued.Path, ms);
            Assert.Equal("precious-404-edit", Encoding.UTF8.GetString(ms.ToArray()));
        }
        finally
        {
            await ops.DrainAndDisposeAsync();
        }
    }

    private sealed class CountingOpenReadBackend(IVaultBackend inner) : IVaultBackend
    {
        public int OpenReadCalls;
        public int ReadRangeCalls;
        public int ReadFileCalls;
        public VaultIndex Index => inner.Index;
        public Task<IReadOnlyList<VaultEntry>> ListChildrenAsync(string directory, CancellationToken ct = default) => inner.ListChildrenAsync(directory, ct);
        public Task<IReadOnlyList<VaultEntry>> ListChildrenNowAsync(string directory, CancellationToken ct = default) => inner.ListChildrenNowAsync(directory, ct);
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref OpenReadCalls);
            return inner.OpenReadAsync(vaultPath, expectedSize, ct);
        }
        public Task<VaultReadHandle> OpenReadAsync(string vaultPath, long expectedSize, string? expectedVersion, CancellationToken ct = default)
        {
            Interlocked.Increment(ref OpenReadCalls);
            return inner.OpenReadAsync(vaultPath, expectedSize, expectedVersion, ct);
        }
        public Task ReadFileAsync(string vaultPath, Stream destination, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ReadFileCalls);
            return inner.ReadFileAsync(vaultPath, destination, ct);
        }
        public Task<int> ReadRangeAsync(string vaultPath, long offset, Memory<byte> destination, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ReadRangeCalls);
            return inner.ReadRangeAsync(vaultPath, offset, destination, ct);
        }
        public Task PutFileAsync(string vaultPath, Stream plaintext, CancellationToken ct = default) => inner.PutFileAsync(vaultPath, plaintext, ct);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, CancellationToken ct = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, ct);
        public Task PutVersionAsync(string vaultPath, Stream plaintext, VaultEntry? expected, DateTime? modifiedUtc, CancellationToken ct = default) => inner.PutVersionAsync(vaultPath, plaintext, expected, modifiedUtc, ct);
        public Task<VaultEntry?> SetModifiedTimeAsync(string vaultPath, DateTime modifiedUtc, string? expectedVersion = null, CancellationToken ct = default) => inner.SetModifiedTimeAsync(vaultPath, modifiedUtc, expectedVersion, ct);
        public Task<bool> ReplaceAsync(string source, string target, string expectedVersion, CancellationToken ct = default) => inner.ReplaceAsync(source, target, expectedVersion, ct);
        public Task AddDirectoryAsync(string vaultPath, CancellationToken ct = default) => inner.AddDirectoryAsync(vaultPath, ct);
        public Task DeleteAsync(string vaultPath, CancellationToken ct = default) => inner.DeleteAsync(vaultPath, ct);
        public Task<bool> DeleteVersionAsync(string vaultPath, string expectedVersion, CancellationToken ct = default) => inner.DeleteVersionAsync(vaultPath, expectedVersion, ct);
        public Task<bool> MoveAsync(string oldPath, string newPath, CancellationToken ct = default) => inner.MoveAsync(oldPath, newPath, ct);
        public Task<bool> CopyAsync(string sourcePath, string destinationPath, CancellationToken ct = default) => inner.CopyAsync(sourcePath, destinationPath, ct);
        public Task<VaultEntry?> CurrentFileAsync(string vaultPath, CancellationToken ct = default) => inner.CurrentFileAsync(vaultPath, ct);
        public Task<IReadOnlyCollection<string>?> ChangedDirectoriesAsync(CancellationToken ct = default) => inner.ChangedDirectoriesAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task Plaintext_zero_byte_read_skips_stream_open_while_write_conflict_guard_stays_intact()
    {
        var (inner, _) = CreateTestBackend();
        await using var backend = new CountingOpenReadBackend(inner);
        using (var empty = new MemoryStream([]))
            await inner.PutFileAsync("empty.txt", empty);
        using (var seed = new MemoryStream("v1-data"u8.ToArray()))
            await inner.PutFileAsync("guarded.txt", seed);

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "ZeroBytePlaintext", cts.Token);

        // 1) Reading a 0-byte existing plaintext file must return EOF without firing any OpenReadAsync/stream call.
        var readInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\empty.txt", DokanFileAccess.GenericRead, FileShare.Read, FileMode.Open, FileOptions.None, FileAttributes.Normal, readInfo));
        var buf = new byte[64];
        Assert.Equal(DokanResult.Success, ops.ReadFile(@"\empty.txt", buf, out var bytesRead, 0, readInfo));
        Assert.Equal(0, bytesRead);
        ops.Cleanup(@"\empty.txt", readInfo);
        ops.CloseFile(@"\empty.txt", readInfo);
        Assert.Equal(0, Volatile.Read(ref backend.OpenReadCalls));
        Assert.Equal(0, Volatile.Read(ref backend.ReadRangeCalls));
        Assert.Equal(0, Volatile.Read(ref backend.ReadFileCalls));

        // 2) PreloadExistingUnlockedAsync write-conflict guard before write must still open with expectedVersion and reject remote changes.
        var writeInfo = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\guarded.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite, FileShare.ReadWrite, FileMode.Open, FileOptions.None, FileAttributes.Normal, writeInfo));
        using (var remote = new MemoryStream("v2-remote"u8.ToArray()))
            await inner.PutFileAsync("guarded.txt", remote);

        Assert.Equal(DokanResult.SharingViolation, ops.WriteFile(@"\guarded.txt", "PATCH"u8.ToArray(), out _, 0, writeInfo));
        Assert.True(Volatile.Read(ref backend.OpenReadCalls) >= 1);
        ops.Cleanup(@"\guarded.txt", writeInfo);
        ops.CloseFile(@"\guarded.txt", writeInfo);
    }

    [Fact]
    public async Task AuditRemediation_High3_Med1_OpenHandle_SourceFileAndDirectory_IdentityBinding()
    {
        await using var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedFile("draft.tmp", "draft-A"u8.ToArray(), objectId: "obj-draft-A");
        backend.SeedFile("report.txt", "report-orig"u8.ToArray(), objectId: "obj-report");
        backend.SeedDir("F1");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "HandleIdentityPlain", cts.Token);

        // (a) Stale open file handle MoveFile(replace: true):
        var fileHandleA = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\draft.tmp", DokanFileAccess.GenericRead | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, fileHandleA));

        await backend.DeleteAsync("draft.tmp");
        backend.SeedFile("draft.tmp", "unrelated-B"u8.ToArray(), objectId: "obj-draft-B");

        var staleReplaceStatus = ops.MoveFile(@"\draft.tmp", @"\report.txt", replace: true, fileHandleA);
        Assert.NotEqual(DokanResult.Success, staleReplaceStatus);
        ops.Cleanup(@"\draft.tmp", fileHandleA);
        ops.CloseFile(@"\draft.tmp", fileHandleA);

        Assert.Equal("report-orig", Encoding.UTF8.GetString(backend.ReadBytes("report.txt")));
        Assert.Equal("unrelated-B", Encoding.UTF8.GetString(backend.ReadBytes("draft.tmp")));

        // (b) Stale open directory handle MoveFile & delete-on-close (Cleanup):
        var dirHandle1 = new FakeFileInfo { IsDirectory = true };
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\F1", DokanFileAccess.GenericRead | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Directory, dirHandle1));
        var dirId1 = await backend.DirectoryObjectIdAsync("F1");
        Assert.False(string.IsNullOrEmpty(dirId1));

        await backend.DeleteEmptyDirectoryAsync("F1");
        backend.SeedDir("F1");
        var dirId2 = await backend.DirectoryObjectIdAsync("F1");
        Assert.False(string.IsNullOrEmpty(dirId2));
        Assert.NotEqual(dirId1, dirId2);

        Assert.NotEqual(DokanResult.Success, ops.MoveFile(@"\F1", @"\F1-moved", replace: false, dirHandle1));
        Assert.NotEqual(DokanResult.Success, ops.DeleteDirectory(@"\F1", dirHandle1));

        dirHandle1.DeletePending = true;
        ops.Cleanup(@"\F1", dirHandle1);
        ops.CloseFile(@"\F1", dirHandle1);

        Assert.Equal(dirId2, await backend.DirectoryObjectIdAsync("F1"));
        Assert.Null(await backend.DirectoryObjectIdAsync("F1-moved"));
    }

    [Fact]
    public async Task Round2_OrdinaryFileRename_EnforcesSourceObjectId_AndAllowsWriteThenRename()
    {
        await using var backend = new CaseSensitiveMemoryVaultBackend();
        backend.SeedFile("source.txt", "file-A"u8.ToArray(), objectId: "obj-source-A");
        backend.SeedFile("edit.txt", "edit-v1"u8.ToArray(), objectId: "obj-edit-1");

        using var cts = new CancellationTokenSource();
        using var ops = new VaultDokanOperations(backend, "OrdinaryRenameIdPlain", cts.Token);

        // (a) Open file A, swap remote path to unrelated file B, then rename through A's handle to unused moved.txt:
        //     MUST reject with FileNotFound and leave B untouched at source.txt.
        var handleA = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\source.txt", DokanFileAccess.GenericRead | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, handleA));

        await backend.DeleteAsync("source.txt");
        backend.SeedFile("source.txt", "unrelated-B"u8.ToArray(), objectId: "obj-source-B");

        Assert.Equal(DokanResult.FileNotFound, ops.MoveFile(@"\source.txt", @"\moved.txt", replace: false, handleA));
        ops.Cleanup(@"\source.txt", handleA);
        ops.CloseFile(@"\source.txt", handleA);

        Assert.Null(await backend.CurrentFileAsync("moved.txt"));
        Assert.Equal("unrelated-B", Encoding.UTF8.GetString(backend.ReadBytes("source.txt")));

        // (b) Legitimate write + flush + rename on the same open handle MUST still succeed.
        var editHandle = new FakeFileInfo();
        Assert.Equal(DokanResult.Success, ops.CreateFile(@"\edit.txt", DokanFileAccess.GenericRead | DokanFileAccess.GenericWrite | DokanFileAccess.Delete, FileShare.ReadWrite | FileShare.Delete, FileMode.Open, FileOptions.None, FileAttributes.Normal, editHandle));
        var updatedBytes = "edit-v2-updated"u8.ToArray();
        Assert.Equal(DokanResult.Success, ops.WriteFile(@"\edit.txt", updatedBytes, out var written, 0, editHandle));
        Assert.Equal(updatedBytes.Length, written);
        Assert.Equal(DokanResult.Success, ops.FlushFileBuffers(@"\edit.txt", editHandle));
        Assert.Equal(DokanResult.Success, ops.MoveFile(@"\edit.txt", @"\edit-renamed.txt", replace: false, editHandle));
        ops.Cleanup(@"\edit-renamed.txt", editHandle);
        ops.CloseFile(@"\edit-renamed.txt", editHandle);

        Assert.Null(await backend.CurrentFileAsync("edit.txt"));
        Assert.Equal("edit-v2-updated", Encoding.UTF8.GetString(backend.ReadBytes("edit-renamed.txt")));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (Exception) { }
    }
}
