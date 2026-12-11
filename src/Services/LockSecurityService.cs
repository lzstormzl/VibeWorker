using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace VibeWorkers.Services;

public static class LockSecurityService
{
    private const string UpperChars = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string LowerChars = "abcdefghijkmnopqrstuvwxyz";
    private const string DigitChars = "23456789";
    private const string SpecialChars = "!@#$%^*()-_=+?";
    private const string AllChars = UpperChars + LowerChars + DigitChars + SpecialChars;

    // Identical DPAPI entropy as standalone LocknApp so existing encrypted Gmail App Password migrates seamlessly
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LocknApp_SelfControl_DPAPI_v1");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>
    /// Generates a cryptographically strong 15-character random password guaranteed to contain
    /// uppercase letters, lowercase letters, digits, and special characters.
    /// </summary>
    public static string GenerateUnlockPassword(int length = 15)
    {
        if (length < 12) length = 15;
        char[] chars = new char[length];

        int idx = 0;
        for (int i = 0; i < 3; i++) chars[idx++] = UpperChars[RandomNumberGenerator.GetInt32(UpperChars.Length)];
        for (int i = 0; i < 3; i++) chars[idx++] = LowerChars[RandomNumberGenerator.GetInt32(LowerChars.Length)];
        for (int i = 0; i < 3; i++) chars[idx++] = DigitChars[RandomNumberGenerator.GetInt32(DigitChars.Length)];
        for (int i = 0; i < 3; i++) chars[idx++] = SpecialChars[RandomNumberGenerator.GetInt32(SpecialChars.Length)];

        while (idx < length)
        {
            chars[idx++] = AllChars[RandomNumberGenerator.GetInt32(AllChars.Length)];
        }

        // Cryptographic Fisher-Yates shuffle
        for (int i = chars.Length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    public static string ComputeSha256(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input ?? string.Empty);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToBase64String(hash);
    }

    public static bool VerifyPasswordHash(string inputPassword, string expectedHash)
    {
        if (string.IsNullOrEmpty(inputPassword) || string.IsNullOrEmpty(expectedHash))
            return false;

        string actualHash = ComputeSha256(inputPassword);
        byte[] a = Encoding.UTF8.GetBytes(actualHash);
        byte[] b = Encoding.UTF8.GetBytes(expectedHash);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static string ProtectString(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return string.Empty;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            inBlob = AllocBlob(plainBytes);
            entropyBlob = AllocBlob(Entropy);

            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                return string.Empty;

            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return Convert.ToBase64String(cipher);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            FreeBlob(inBlob);
            FreeBlob(entropyBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static string UnprotectString(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText)) return string.Empty;

        DATA_BLOB inBlob = default;
        DATA_BLOB entropyBlob = default;
        DATA_BLOB outBlob = default;

        try
        {
            byte[] cipherBytes = Convert.FromBase64String(cipherText);
            inBlob = AllocBlob(cipherBytes);
            entropyBlob = AllocBlob(Entropy);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                return string.Empty;

            byte[] plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            FreeBlob(inBlob);
            FreeBlob(entropyBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DATA_BLOB AllocBlob(byte[] data)
    {
        IntPtr ptr = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, ptr, data.Length);
        return new DATA_BLOB { cbData = data.Length, pbData = ptr };
    }

    private static void FreeBlob(DATA_BLOB blob)
    {
        if (blob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(blob.pbData);
    }
}
