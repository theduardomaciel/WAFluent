using System.Runtime.InteropServices;
using System.Text;

namespace WhatsAppNative.Helpers;

/// <summary>
/// A short secret at rest (the GIPHY key), sealed with Windows' DPAPI so only the Windows account
/// that sealed it can open it: the file holds a base64 blob, and the same file is useless on another
/// PC or to another user. It is not protection against something already running as you.
/// </summary>
public static class Secret
{
    /// <summary>No prompt from the system: this runs while a file is read or written.</summary>
    private const int UiForbidden = 0x1;

    /// <summary>Seals <paramref name="plain"/> for the current Windows user ("" stays "").</summary>
    public static string Seal(string plain)
    {
        WhatsAppNative.Helpers.NativeAudit.Hit("secret.seal");
        if (plain.Length == 0) return "";
        var bytes = Encoding.UTF8.GetBytes(plain);
        var input = Blob(bytes);
        var output = new DataBlob();
        try
        {
            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)) return "";
            return Convert.ToBase64String(Bytes(output));
        }
        finally
        {
            Free(ref input);
            Free(ref output);
        }
    }

    /// <summary>Opens a sealed value; "" when it was sealed by another account, or is not sealed at all.</summary>
    public static string Open(string sealedValue)
    {
        WhatsAppNative.Helpers.NativeAudit.Hit("secret.open");
        if (sealedValue.Length == 0) return "";
        byte[] bytes;
        try { bytes = Convert.FromBase64String(sealedValue); }
        catch (FormatException) { return ""; }
        var input = Blob(bytes);
        var output = new DataBlob();
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)) return "";
            return Encoding.UTF8.GetString(Bytes(output));
        }
        finally
        {
            Free(ref input);
            Free(ref output);
        }
    }

    private static DataBlob Blob(byte[] bytes)
    {
        var blob = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Marshal.Copy(bytes, 0, blob.Data, bytes.Length);
        return blob;
    }

    private static byte[] Bytes(DataBlob blob)
    {
        var bytes = new byte[blob.Size];
        Marshal.Copy(blob.Data, bytes, 0, blob.Size);
        return bytes;
    }

    /// <summary>DPAPI hands its output back from its own allocator.</summary>
    private static void Free(ref DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero) return;
        WhatsAppNative.Helpers.NativeAudit.Hit("secret.localfree"); LocalFree(blob.Data);
        blob.Data = IntPtr.Zero;
        blob.Size = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
                                               IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy,
                                                  IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
