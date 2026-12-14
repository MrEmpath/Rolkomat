using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Rollkomat.Core.Configuration;

namespace Rollkomat.App.Security;

/// <summary>
/// Encrypts and decrypts local API tokens using Windows DPAPI (CurrentUser scope)
/// so credentials stored in %LocalAppData%\Rollkomat\local-settings.json are never plaintext.
/// </summary>
public sealed class WindowsDpapiTokenProtector : ITokenProtector
{
    private const int CryptProtectUiForbidden = 0x1;

    // Application-specific entropy binds protected tokens to Rollkomat on the current Windows user profile.
    private static readonly byte[] EntropyBytes = Encoding.UTF8.GetBytes("Rollkomat.LocalAi.BearerToken.v1");

    /// <inheritdoc />
    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        DataBlob inputBlob = default;
        DataBlob entropyBlob = default;
        DataBlob outputBlob = default;

        try
        {
            inputBlob = CreateBlob(plainBytes);
            entropyBlob = CreateBlob(EntropyBytes);

            bool ok = CryptProtectData(
                ref inputBlob,
                "Rollkomat Local AI Bearer Token",
                ref entropyBlob,
                nint.Zero,
                nint.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows DPAPI failed to protect the API token.");
            }

            byte[] protectedBytes = new byte[outputBlob.CbData];
            Marshal.Copy(outputBlob.PbData, protectedBytes, 0, outputBlob.CbData);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(plainBytes);
            FreeHGlobalBlob(ref inputBlob);
            FreeHGlobalBlob(ref entropyBlob);
            FreeLocalBlob(ref outputBlob);
        }
    }

    /// <inheritdoc />
    public string Unprotect(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return string.Empty;
        }

        byte[] protectedBytes = Convert.FromBase64String(protectedBase64.Trim());
        DataBlob inputBlob = default;
        DataBlob entropyBlob = default;
        DataBlob outputBlob = default;

        try
        {
            inputBlob = CreateBlob(protectedBytes);
            entropyBlob = CreateBlob(EntropyBytes);

            bool ok = CryptUnprotectData(
                ref inputBlob,
                nint.Zero,
                ref entropyBlob,
                nint.Zero,
                nint.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows DPAPI failed to unprotect the API token.");
            }

            byte[] plainBytes = new byte[outputBlob.CbData];
            try
            {
                Marshal.Copy(outputBlob.PbData, plainBytes, 0, outputBlob.CbData);
                return Encoding.UTF8.GetString(plainBytes);
            }
            finally
            {
                Array.Clear(plainBytes);
            }
        }
        finally
        {
            FreeHGlobalBlob(ref inputBlob);
            FreeHGlobalBlob(ref entropyBlob);
            FreeLocalBlob(ref outputBlob);
        }
    }

    private static DataBlob CreateBlob(byte[] bytes)
    {
        nint ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { CbData = bytes.Length, PbData = ptr };
    }

    private static void FreeHGlobalBlob(ref DataBlob blob)
    {
        if (blob.PbData != nint.Zero)
        {
            // Zero unmanaged memory before releasing sensitive plaintext/entropy buffers.
            if (blob.CbData > 0)
            {
                byte[] zeros = new byte[blob.CbData];
                Marshal.Copy(zeros, 0, blob.PbData, blob.CbData);
            }

            Marshal.FreeHGlobal(blob.PbData);
            blob.PbData = nint.Zero;
            blob.CbData = 0;
        }
    }

    private static void FreeLocalBlob(ref DataBlob blob)
    {
        if (blob.PbData != nint.Zero)
        {
            if (blob.CbData > 0)
            {
                byte[] zeros = new byte[blob.CbData];
                Marshal.Copy(zeros, 0, blob.PbData, blob.CbData);
            }

            // Buffers returned by CryptProtectData/CryptUnprotectData are allocated via LocalAlloc.
            LocalFree(blob.PbData);
            blob.PbData = nint.Zero;
            blob.CbData = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public nint PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}
