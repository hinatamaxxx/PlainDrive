using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace CryptDrive.Windows;

/// <summary>
/// What a file or folder of this PC is, whatever its name: the volume it is on and its 128-bit id there
/// (FILE_ID_INFO). Two looks at a name that give two identities are two different files, also when size, time and
/// content are the same (a file replaced by a copy of itself).
/// </summary>
public readonly record struct FileIdentity(ulong VolumeSerial, UInt128 FileId)
{
    public override string ToString() => $"{VolumeSerial:x16}:{FileId:x32}";
}

/// <summary>
/// O(1) immutability stamp of a local file captured on an open handle (<see cref="FileHandles.CaptureStamp"/>).
/// <see cref="MatchesUnchanged"/> returns true ONLY when the volume has an active NTFS USN (&gt; 0) and
/// <see cref="FileId"/>, <see cref="Length"/>, <see cref="Usn"/>, <see cref="ChangeTicks"/>, and
/// <see cref="LastWriteTicks"/> all match identically; any write, truncation, attribute edit, or timestamp tamper
/// advances NTFS USN and ChangeTime. On non-NTFS volumes or when USN is unavailable (<see cref="Usn"/> is null),
/// <see cref="MatchesUnchanged"/> returns false so callers automatically fall back to 1-pass SHA-256 verification.
/// </summary>
public readonly record struct LocalFileStamp(
    FileIdentity? FileId,
    long Length,
    long LastWriteTicks,
    long ChangeTicks,
    long? Usn)
{
    public bool MatchesUnchanged(LocalFileStamp before) =>
        Usn is > 0
        && before.Usn == Usn
        && FileId is not null
        && FileId == before.FileId
        && Length == before.Length
        && ChangeTicks == before.ChangeTicks
        && LastWriteTicks == before.LastWriteTicks;
}

/// <summary>
/// The few Win32 calls that tie a check of a file of this PC to what is then done with it (contract E of the round-3
/// audit): a file or folder is opened once, without following a link (FILE_FLAG_OPEN_REPARSE_POINT), what it is is read
/// from that very handle (its id, its reparse tag, its length, its bytes), and a delete or a rename is set on that
/// handle (<c>SetFileInformationByHandle</c>). Nothing here resolves a path a second time: what was checked is what is
/// deleted or renamed, or nothing is. A handle opened without FILE_SHARE_WRITE / FILE_SHARE_DELETE keeps any other
/// program from writing to, replacing, renaming or deleting the file while it is held (such an attempt is a sharing
/// violation, and so is opening a file another program is writing).
/// </summary>
public static class FileHandles
{
    public const uint GenericRead = 0x80000000;
    public const uint Delete = 0x00010000;
    public const uint WriteData = 0x0002;
    public const uint ReadAttributes = 0x0080;
    public const uint WriteAttributes = 0x0100;
    private const uint OpenExisting = 3;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const uint FlagBackupSemantics = 0x02000000;
    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileIdInfoClass = 18;
    private const uint FsctlReadFileUsnData = 0x000900EB;
    public const uint AttributeReparsePoint = 0x400;
    public const uint AttributeDirectory = 0x10;
    public const uint AttributeReadOnly = 0x1;
    private const uint AttributeNormal = 0x80;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint pathLength, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSizeEx(SafeFileHandle file, out long fileSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileBasicInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileAttributeTagInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref FileBasicInfo information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer, uint inSize, byte* outBuffer, uint outSize, out uint bytesReturned, NativeOverlapped* overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    /// <summary>Win32 errors returned when a filesystem (exFAT, FAT32, SMB, WebDAV, WSL, UDF) does not support an info class.</summary>
    internal static bool IsUnsupportedInfoError(int error) => error is 1 or 50 or 87 or 120 or 124;

    /// <summary>Whether an <see cref="IOException"/> carries a Win32 unsupported-filesystem/info-class HRESULT.</summary>
    internal static bool IsUnsupportedInfoError(IOException error) => IsUnsupportedInfoError(error.HResult & 0xFFFF);

    /// <summary>For the tests: replaces the FileAttributeTagInfo query to simulate exFAT/FAT32/SMB/WSL error codes.</summary>
    internal static readonly AsyncLocal<Func<SafeFileHandle, (bool Ok, int Error, uint Attributes, uint ReparseTag)>?> AttributeTagExForTesting = new();

    /// <summary>
    /// Opens a file (or with <paramref name="directory"/> a folder) by its full path without following a link. A
    /// failure is an <see cref="IOException"/> whose HResult is Windows' error (a sharing violation stays recognisable).
    /// Retries once with the ordinary path spelling if a redirector (such as <c>\\wsl.localhost\…</c>) rejects <c>\\?\</c>.
    /// </summary>
    public static SafeFileHandle Open(string path, uint access, FileShare share, bool directory = false) =>
        OpenCore(path, access, share, directory, followLinks: false);

    private static SafeFileHandle OpenCore(string path, uint access, FileShare share, bool directory, bool followLinks)
    {
        var flags = (followLinks ? 0u : FlagOpenReparsePoint) | (directory ? FlagBackupSemantics : 0u);
        var extended = LongPath(path);
        var handle = CreateFile(extended, access, (uint)share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (error is 1 or 50 or 53 or 87 or 123 or 161 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var ordinary = Path.GetFullPath(path);
            if (!string.Equals(ordinary, extended, StringComparison.Ordinal))
            {
                var fallback = CreateFile(ordinary, access, (uint)share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
                if (!fallback.IsInvalid) return fallback;
                fallback.Dispose();
            }
        }
        throw Failure(error);
    }

    /// <summary>
    /// <paramref name="path"/> as a full Win32 path that no MAX_PATH limit applies to: <c>\\?\C:\…</c>, or
    /// <c>\\?\UNC\server\share\…</c> for a network path (already prefixed paths and device paths are kept as they are).
    /// </summary>
    public static string LongPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>A Win32 error as the exception .NET gives for it (FileNotFound, sharing violation, access denied…).</summary>
    public static Exception Failure(int error) =>
        Marshal.GetExceptionForHR(unchecked((int)0x80070000 | error)) is { } known and (IOException or UnauthorizedAccessException)
            ? known : new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000 | error));

    public static FileIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out FileIdInfo info, (uint)Marshal.SizeOf<FileIdInfo>())) throw Failure(Marshal.GetLastWin32Error());
        return new FileIdentity(info.VolumeSerialNumber, new UInt128(info.FileIdHigh, info.FileIdLow));
    }

    /// <summary>The handle's 128-bit file identity, or null on filesystems that do not support FILE_ID_INFO (exFAT, FAT32, SMB).</summary>
    public static FileIdentity? TryIdentity(SafeFileHandle handle)
    {
        try { return Identity(handle); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Captures an O(1) <see cref="LocalFileStamp"/> on <paramref name="handle"/> (FileId, Length, LastWriteTime,
    /// ChangeTime, and NTFS USN via <c>FSCTL_READ_FILE_USN_DATA</c> when supported). Tolerates non-NTFS volumes
    /// and inactive USN journals by returning <c>Usn = null</c> without throwing.
    /// </summary>
    public static LocalFileStamp CaptureStamp(SafeFileHandle handle, bool overlapped = false)
    {
        var fileId = TryIdentity(handle);
        if (!GetFileSizeEx(handle, out var length)) length = 0;
        long lastWriteTicks = 0, changeTicks = 0;
        if (GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            lastWriteTicks = basic.LastWriteTime;
            changeTicks = basic.ChangeTime;
        }
        else if (GetFileInformationByHandle(handle, out var legacy))
        {
            lastWriteTicks = unchecked((long)legacy.LastWriteTime);
        }
        var usn = TryReadUsn(handle, overlapped || handle.IsAsync);
        return new LocalFileStamp(fileId, length, lastWriteTicks, changeTicks, usn);
    }

    private static unsafe long? TryReadUsn(SafeFileHandle handle, bool overlapped)
    {
        Span<byte> buffer = stackalloc byte[1024];
        uint returned;
        fixed (byte* ptr = buffer)
        {
            if (!overlapped)
            {
                if (!DeviceIoControl(handle, FsctlReadFileUsnData, IntPtr.Zero, 0, ptr, (uint)buffer.Length, out returned, null))
                    return null;
            }
            else
            {
                using var done = new ManualResetEvent(false);
                var handleAdded = false;
                var eventAdded = false;
                try
                {
                    handle.DangerousAddRef(ref handleAdded);
                    done.SafeWaitHandle.DangerousAddRef(ref eventAdded);
                    var nativeOverlapped = new NativeOverlapped
                    {
                        EventHandle = done.SafeWaitHandle.DangerousGetHandle() | 1
                    };
                    if (!DeviceIoControl(handle, FsctlReadFileUsnData, IntPtr.Zero, 0, ptr, (uint)buffer.Length, out _, &nativeOverlapped) &&
                        Marshal.GetLastWin32Error() != ErrorIoPending)
                        return null;
                    if (!GetOverlappedResult(handle, &nativeOverlapped, out var transferred, wait: true))
                        return null;
                    returned = (uint)transferred;
                }
                catch (ObjectDisposedException) { return null; }
                finally
                {
                    if (eventAdded) done.SafeWaitHandle.DangerousRelease();
                    if (handleAdded) handle.DangerousRelease();
                }
            }
        }
        if (returned < 32) return null;
        var major = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        long usn;
        if (major == 2 && returned >= 32)
            usn = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(24, 8));
        else if (major == 3 && returned >= 48)
            usn = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(40, 8));
        else
            return null;
        return usn > 0 ? usn : null;
    }

    /// <summary>
    /// Clears <see cref="AttributeReadOnly"/> directly on <paramref name="handle"/> via <c>FileBasicInfo</c> without
    /// altering timestamps or re-opening by path (NTFS, exFAT, FAT32, ReFS). Returns true if ReadOnly was cleared.
    /// </summary>
    public static bool ClearReadOnly(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo current, (uint)Marshal.SizeOf<FileBasicInfo>()))
            return false;
        if ((current.FileAttributes & AttributeReadOnly) == 0) return false;
        var next = current.FileAttributes & ~AttributeReadOnly;
        var updated = new FileBasicInfo { FileAttributes = next == 0 ? AttributeNormal : next };
        if (!SetFileInformationByHandle(handle, FileBasicInfoClass, ref updated, (uint)Marshal.SizeOf<FileBasicInfo>()))
            throw Failure(Marshal.GetLastWin32Error());
        return true;
    }

    /// <summary>Restores <see cref="AttributeReadOnly"/> on <paramref name="handle"/> without altering timestamps.</summary>
    public static void RestoreReadOnly(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo current, (uint)Marshal.SizeOf<FileBasicInfo>()))
            return;
        if ((current.FileAttributes & AttributeReadOnly) != 0) return;
        var updated = new FileBasicInfo { FileAttributes = (current.FileAttributes & ~AttributeNormal) | AttributeReadOnly };
        SetFileInformationByHandle(handle, FileBasicInfoClass, ref updated, (uint)Marshal.SizeOf<FileBasicInfo>());
    }

    /// <summary>
    /// The attributes and the reparse tag (0 for none) of what the handle is open on. Falls back to
    /// <c>GetFileInformationByHandle</c> when <c>FileAttributeTagInfo</c> is unsupported (exFAT, FAT32, SMB, WSL, UDF)
    /// and the item has no reparse-point attribute; reparse points whose tag cannot be read still fail closed.
    /// </summary>
    public static (uint Attributes, uint ReparseTag) AttributeTag(SafeFileHandle handle)
    {
        bool ok;
        int error;
        FileAttributeTagInfo info;
        if (AttributeTagExForTesting.Value is { } replaced)
        {
            var result = replaced(handle);
            ok = result.Ok;
            error = result.Error;
            info = new FileAttributeTagInfo { FileAttributes = result.Attributes, ReparseTag = result.ReparseTag };
        }
        else
        {
            ok = GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out info, (uint)Marshal.SizeOf<FileAttributeTagInfo>());
            error = ok ? 0 : Marshal.GetLastWin32Error();
        }
        if (ok) return (info.FileAttributes, (info.FileAttributes & AttributeReparsePoint) != 0 ? info.ReparseTag : 0);
        if (IsUnsupportedInfoError(error) && GetFileInformationByHandle(handle, out var legacy) && (legacy.FileAttributes & AttributeReparsePoint) == 0)
            return (legacy.FileAttributes, 0);
        throw Failure(error);
    }

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: the data (of a file) or the names (of a folder) are not on this PC yet.</summary>
    public const FileAttributes RecallOnDataAccessAttribute = (FileAttributes)0x00400000;

    /// <summary>
    /// Whether <paramref name="attributes"/> are those of a Cloud Files folder Windows has not populated yet (its names are
    /// still in the cloud only): a folder marked RECALL_ON_DATA_ACCESS, or OFFLINE. The one test for "a cloud folder never
    /// opened" (Wave 3, Fable R-1): up to Wave 2 fifteen walks tested FILE_ATTRIBUTE_RECALL_ON_OPEN (0x40000), which
    /// Windows never sets on a Cloud Files folder (it is ProjFS's), so every such test was false; checked live on
    /// 2026-12-05 (exposed: 0x00403410 DIR|REPARSE|RECALL_DATA|OFFLINE; disguised: 0x00402010 DIR|RECALL_DATA).
    /// </summary>
    public static bool IsUnopenedCloudFolder(FileAttributes attributes) =>
        (attributes & FileAttributes.Directory) != 0 && (attributes & (RecallOnDataAccessAttribute | FileAttributes.Offline)) != 0;

    /// <summary>
    /// Whether an error is one of Windows' Cloud Files errors (ERROR_CLOUD_FILE_*, 358–406 as an HRESULT): above all
    /// ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING (0x8007016A, the provider disconnected) and
    /// ERROR_CLOUD_FILE_PROVIDER_TERMINATED (0x80070194, its process ended). A folder that cannot be listed so is a cloud
    /// folder whose names are not on this PC: it holds nothing of this PC's (Fable N-3), unlike a folder that cannot be
    /// read for any other reason (which is "not known now", never "empty").
    /// </summary>
    public static bool IsCloudFileError(Exception error) =>
        error is IOException && (uint)error.HResult is >= 0x80070166u and <= 0x80070196u;

    /// <summary>Windows' Cloud Files placeholders (IO_REPARSE_TAG_CLOUD and CLOUD_1…F): a vault's own items, not links.</summary>
    public static bool IsCloudTag(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;

    /// <summary>A reparse point that is no Cloud Files placeholder: a junction, a symbolic link, or a tag this code does not know. Never followed, never removed.</summary>
    public static bool IsForeignReparse(uint tag) => tag != 0 && !IsCloudTag(tag);

    /// <summary>Returns true when <paramref name="fullPath"/> is a directory with a foreign reparse point (junction/symlink/unknown tag) or cannot be probed safely.</summary>
    public static bool IsForeignReparseDirectory(string fullPath)
    {
        try
        {
            using var handle = Open(fullPath, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory: true);
            return IsForeignReparse(AttributeTag(handle).ReparseTag);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Walks every directory segment from <paramref name="root"/> down to the parent of <paramref name="fullPath"/>
    /// without following links and returns true if any intermediate directory is a foreign reparse point (junction/symlink).
    /// </summary>
    public static bool HasForeignReparseAncestor(string root, string fullPath)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var dir = Path.GetDirectoryName(Path.GetFullPath(fullPath));
        while (!string.IsNullOrEmpty(dir))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(dir);
            if (IsForeignReparseDirectory(trimmed)) return true;
            if (string.Equals(trimmed, normalizedRoot, StringComparison.OrdinalIgnoreCase)) return false;
            if (!trimmed.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;
            dir = Path.GetDirectoryName(trimmed);
        }
        return false;
    }

    /// <summary>
    /// Whether the attributes and reparse tag read on a handle (<see cref="AttributeTag"/>) are those of a Cloud Files
    /// placeholder Windows marks in sync (CfGetPlaceholderStateFromAttributeTag): read on the handle a check is made
    /// through, so the state is the one of the file that handle holds.
    /// </summary>
    public static bool IsInSyncState(uint attributes, uint tag) =>
        IsCloudTag(tag) && Vanara.PInvoke.CldApi.CfGetPlaceholderStateFromAttributeTag((Vanara.PInvoke.FileFlagsAndAttributes)attributes, tag)
            .HasFlag(Vanara.PInvoke.CldApi.CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_IN_SYNC);

    /// <summary>
    /// Queries <c>CfGetPlaceholderInfo(CF_PLACEHOLDER_INFO_STANDARD)</c> directly on an already-open handle.
    /// Returns <see langword="true"/> only when Windows confirms the handle is a Cloud Files placeholder and supplies
    /// its <paramref name="onDiskDataSize"/> and <paramref name="modifiedDataSize"/>; fails closed (<see langword="false"/>)
    /// for plain files or any query error.
    /// </summary>
    public static bool TryGetPlaceholderDataSizes(SafeFileHandle handle, out long onDiskDataSize, out long modifiedDataSize)
    {
        onDiskDataSize = 0;
        modifiedDataSize = 0;
        if (handle.IsInvalid || handle.IsClosed) return false;
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var info = Vanara.PInvoke.CldApi.CfGetPlaceholderInfo<Vanara.PInvoke.CldApi.CF_PLACEHOLDER_STANDARD_INFO>(
                new Vanara.PInvoke.HFILE(handle.DangerousGetHandle()));
            onDiskDataSize = info.OnDiskDataSize;
            modifiedDataSize = info.ModifiedDataSize;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    /// <summary>
    /// Whether a verified Cloud Files placeholder handle is safe as having no unsent local bytes:
    /// either Windows marks it <c>IN_SYNC</c> (<see cref="IsInSyncState"/>), OR it is a cloud-only stub
    /// (<c>RECALL_ON_DATA_ACCESS</c> or <c>OFFLINE</c>) for which <c>CfGetPlaceholderInfo</c> explicitly confirms
    /// <c>OnDiskDataSize == 0 &amp;&amp; ModifiedDataSize == 0</c> (such as a dehydrated placeholder whose timestamp
    /// was touched). Fails closed whenever <c>ModifiedDataSize &gt; 0</c>, <c>OnDiskDataSize &gt; 0</c> with
    /// <c>!IN_SYNC</c>, or <c>CfGetPlaceholderInfo</c> cannot confirm <c>0 / 0</c>.
    /// </summary>
    public static bool IsInSyncOrZeroLocalData(SafeFileHandle handle, uint attributes, uint tag)
    {
        if (IsForeignReparse(tag)) return false;
        if (IsCloudTag(tag) && IsInSyncState(attributes, tag)) return true;
        const uint cloudOnlyMask = (uint)RecallOnDataAccessAttribute | (uint)FileAttributes.Offline;
        if ((attributes & cloudOnlyMask) == 0) return false;
        return TryGetPlaceholderDataSizes(handle, out var onDisk, out var modified)
            && onDisk == 0
            && modified == 0;
    }

    /// <summary>
    /// The SHA-256 of the file's bytes, read through the handle itself (from its start to <paramref name="length"/>).
    /// <paramref name="cancel"/> is looked at between two chunks (a deadline: the read stops, OperationCanceledException).
    /// </summary>
    public static byte[] Sha256(SafeFileHandle handle, long length, CancellationToken cancel = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long offset = 0;
            while (offset < length)
            {
                cancel.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - offset)), offset);
                if (read == 0) throw new IOException("The file ended before its length.");
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            // (one byte more: a file that grew meanwhile is not the one checked)
            if (RandomAccess.Read(handle, buffer.AsSpan(0, 1), offset) != 0) throw new IOException("The file grew while it was read.");
            return hash.GetHashAndReset();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, Math.Max(length, 1)))));
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadFile(SafeFileHandle file, byte* buffer, int toRead, IntPtr read, System.Threading.NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetOverlappedResult(SafeFileHandle file, System.Threading.NativeOverlapped* overlapped, out int transferred, [MarshalAs(UnmanagedType.Bool)] bool wait);

    private const int ErrorIoPending = 997;
    private const int ErrorHandleEof = 38;

    /// <summary>
    /// The SHA-256 of the file's bytes (from its start to <paramref name="length"/>), read through a handle opened for
    /// overlapped I/O that another component already bound to its own I/O completion port: the protected handle of
    /// <c>CfOpenFileWithOplock</c> (its oplock is watched through that port). <see cref="Sha256"/> cannot read such a handle:
    /// .NET's <see cref="RandomAccess"/> binds an asynchronous handle to its thread pool first, and Windows refuses a
    /// second binding ("BindHandle for ThreadPool failed on this handle", an <see cref="IOException"/>; live check
    /// 2026-12-05: every update of a file with content of its own failed so, and a conflict copy was sent again and
    /// again). Each read here is an overlapped ReadFile waited for on an event of its own whose low-order bit is set, so
    /// Windows posts nothing to that completion port (ReadFile's documentation), and nothing is bound.
    /// </summary>
    public static unsafe byte[] Sha256Overlapped(SafeFileHandle handle, long length, CancellationToken cancel = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var done = new ManualResetEvent(false);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        var handleAdded = false;
        var eventAdded = false;
        try
        {
            handle.DangerousAddRef(ref handleAdded);
            done.SafeWaitHandle.DangerousAddRef(ref eventAdded);
            long offset = 0;
            while (offset < length)
            {
                cancel.ThrowIfCancellationRequested();
                var read = Read(buffer, (int)Math.Min(buffer.Length, length - offset), offset);
                if (read == 0) throw new IOException("The file ended before its length.");
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            cancel.ThrowIfCancellationRequested();
            // (one byte more: a file that grew meanwhile is not the one checked)
            if (Read(buffer, 1, offset) != 0) throw new IOException("The file grew while it was read.");
            return hash.GetHashAndReset();
        }
        finally
        {
            if (eventAdded) done.SafeWaitHandle.DangerousRelease();
            if (handleAdded) handle.DangerousRelease();
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, Math.Max(length, 1)))));
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        int Read(byte[] into, int count, long at)
        {
            done.Reset();
            // (on the stack, and waited for before this returns: Windows never writes to it after)
            var overlapped = new System.Threading.NativeOverlapped
            {
                OffsetLow = unchecked((int)at),
                OffsetHigh = (int)(at >> 32),
                EventHandle = done.SafeWaitHandle.DangerousGetHandle() | 1
            };
            fixed (byte* target = into)
            {
                if (!ReadFile(handle, target, count, IntPtr.Zero, &overlapped))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorHandleEof) return 0;
                    if (error != ErrorIoPending) throw Failure(error);
                }
                if (GetOverlappedResult(handle, &overlapped, out var transferred, wait: true)) return transferred;
                var failed = Marshal.GetLastWin32Error();
                if (failed == ErrorHandleEof) return 0;
                throw Failure(failed);
            }
        }
    }

    /// <summary>
    /// Marks the very file (or empty folder) the handle is open on for deletion (FILE_DISPOSITION_INFO.DeleteFile = 1):
    /// it goes when the handle is closed. A folder that holds anything is refused by Windows.
    /// </summary>
    public static void MarkForDeletion(SafeFileHandle handle)
    {
        byte deleteFile = 1;
        if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, ref deleteFile, 1)) throw Failure(Marshal.GetLastWin32Error());
    }

    /// <summary>The folder's id, read on a handle that does not follow a link (null when it cannot be opened).</summary>
    public static FileIdentity? IdentityOf(string path, bool directory)
    {
        try
        {
            using var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory);
            return Identity(handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The target's 128-bit identity, following junctions and symbolic links (null when it cannot be opened).</summary>
    public static FileIdentity? TargetIdentityOf(string path, bool directory)
    {
        try
        {
            using var handle = OpenCore(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory, followLinks: true);
            return Identity(handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The canonical Win32 path after following junctions, symbolic links, and subst drives (null when it cannot be resolved).</summary>
    public static string? FinalPathOf(string path, bool directory)
    {
        try
        {
            using var handle = OpenCore(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, directory, followLinks: true);
            var buffer = new char[512];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) return null;
            if (length >= buffer.Length)
            {
                buffer = new char[length + 1];
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
                if (length == 0 || length >= buffer.Length) return null;
            }
            var resolved = new string(buffer, 0, (int)length);
            if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                resolved = @"\\" + resolved[8..];
            else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
                resolved = resolved[4..];
            return resolved.Length == 3 && resolved[1] == ':' && resolved[2] == '\\' ? resolved : resolved.TrimEnd('\\');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
}
