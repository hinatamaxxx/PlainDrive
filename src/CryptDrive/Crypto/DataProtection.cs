using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CryptDrive.Crypto;

/// <summary>
/// Encrypts what CryptDrive keeps on this PC for this user only (vault keys remembered, the Google sign-in): Windows'
/// data protection (DPAPI) for the current Windows user.
/// </summary>
public static class DataProtection
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }

    public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);
    public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

    private static byte[] Run(byte[] data, byte[] entropy, bool protect)
    {
        var input = Pin(data);
        var extra = Pin(entropy);
        try
        {
            var ok = protect
                ? CryptProtectData(ref input.Blob, null, ref extra.Blob, IntPtr.Zero, IntPtr.Zero, 0x1, out var output)
                : CryptUnprotectData(ref input.Blob, IntPtr.Zero, ref extra.Blob, IntPtr.Zero, IntPtr.Zero, 0x1, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                // The unprotected key (or the protected copy) must not stay in the freed memory.
                if (output.Data != IntPtr.Zero && output.Size > 0) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
        finally { input.Handle.Free(); extra.Handle.Free(); }
    }

    private static (GCHandle Handle, Blob Blob) Pin(byte[] value)
    {
        var handle = GCHandle.Alloc(value, GCHandleType.Pinned);
        return (handle, new Blob { Size = value.Length, Data = handle.AddrOfPinnedObject() });
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob data, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob data, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
