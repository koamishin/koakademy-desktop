using System.Runtime.InteropServices;
using System.Text;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Services.Security;

/// <summary>
/// Trim-safe &amp; NativeAOT-safe Windows DPAPI (CryptProtectData / CryptUnprotectData, CurrentUser scope)
/// for encrypting offline student caches, enrollment drafts, and workstation activity logs at rest.
/// </summary>
public static class WindowsDpapiHelper
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;
    private static readonly byte[] MagicHeader = "KADP1\0"u8.ToArray();

    public static byte[] ProtectText(string plainText, bool encrypt)
    {
        var utf8 = Encoding.UTF8.GetBytes(plainText);
        if (!encrypt)
        {
            return utf8;
        }

        if (TryProtectBytes(utf8, out var cipher) && cipher is not null)
        {
            var framed = new byte[MagicHeader.Length + cipher.Length];
            Buffer.BlockCopy(MagicHeader, 0, framed, 0, MagicHeader.Length);
            Buffer.BlockCopy(cipher, 0, framed, MagicHeader.Length, cipher.Length);
            return framed;
        }

        return utf8;
    }

    public static string? UnprotectText(byte[] rawBytes)
    {
        if (rawBytes.Length == 0)
        {
            return string.Empty;
        }

        if (HasMagicHeader(rawBytes))
        {
            var cipher = new byte[rawBytes.Length - MagicHeader.Length];
            Buffer.BlockCopy(rawBytes, MagicHeader.Length, cipher, 0, cipher.Length);
            if (TryUnprotectBytes(cipher, out var plain) && plain is not null)
            {
                return Encoding.UTF8.GetString(plain);
            }

            return null;
        }

        // Seamless backwards compatibility with legacy unencrypted JSON files.
        return Encoding.UTF8.GetString(rawBytes);
    }

    public static bool IsProtectedPayload(byte[] rawBytes) => HasMagicHeader(rawBytes);

    private static bool HasMagicHeader(byte[] bytes)
    {
        if (bytes.Length < MagicHeader.Length)
        {
            return false;
        }

        for (var i = 0; i < MagicHeader.Length; i++)
        {
            if (bytes[i] != MagicHeader[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryProtectBytes(byte[] plainBytes, out byte[]? protectedBytes)
    {
        protectedBytes = null;
        if (plainBytes.Length == 0)
        {
            protectedBytes = [];
            return true;
        }

        var inPtr = Marshal.AllocHGlobal(plainBytes.Length);
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(plainBytes, 0, inPtr, plainBytes.Length);
            var inBlob = new DataBlob
            {
                CbData = plainBytes.Length,
                PbData = inPtr,
            };

            if (!CryptProtectData(ref inBlob, BrandConfig.StorageFolder, 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                return false;
            }

            if (outBlob.PbData == 0 || outBlob.CbData <= 0)
            {
                return false;
            }

            var result = new byte[outBlob.CbData];
            Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
            protectedBytes = result;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.PbData != 0)
            {
                LocalFree(outBlob.PbData);
            }
        }
    }

    private static bool TryUnprotectBytes(byte[] cipherBytes, out byte[]? plainBytes)
    {
        plainBytes = null;
        if (cipherBytes.Length == 0)
        {
            plainBytes = [];
            return true;
        }

        var inPtr = Marshal.AllocHGlobal(cipherBytes.Length);
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(cipherBytes, 0, inPtr, cipherBytes.Length);
            var inBlob = new DataBlob
            {
                CbData = cipherBytes.Length,
                PbData = inPtr,
            };

            if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                return false;
            }

            if (outBlob.PbData == 0 || outBlob.CbData < 0)
            {
                return false;
            }

            var result = new byte[outBlob.CbData];
            if (outBlob.CbData > 0)
            {
                Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
            }
            plainBytes = result;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.PbData != 0)
            {
                LocalFree(outBlob.PbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public nint PbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint hMem);
}
