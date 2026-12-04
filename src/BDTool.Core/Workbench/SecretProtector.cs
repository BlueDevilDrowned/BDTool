using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Core.Workbench;

/// <summary>
/// CC-Switch 密钥保护辅助类：
/// Windows 下通过 P/Invoke 调用 DPAPI（crypt32.dll）执行用户级加密，零外部 NuGet 依赖；
/// 非 Windows 平台使用 AES-GCM 隔离密钥文件回退，并负责 API Key 掩码脱敏。
/// </summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:v1:";
    private const string AesGcmPrefix = "aesgcm:v1:";
    private const int CryptProtectUiForbidden = 0x1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const string KeyDescription = "BDTool.ModelProfile.ApiKey";

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>将明文密钥加密为带版本前缀的受保护载荷。</summary>
    public static string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        if (plaintext.Length == 0)
        {
            return string.Empty;
        }

        byte[] plainBytes = s_strictUtf8.GetBytes(plaintext);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                byte[] protectedBytes = ProtectWithDpapi(plainBytes);
                return DpapiPrefix + Convert.ToBase64String(protectedBytes);
            }

            byte[] aesPayload = ProtectWithAesGcm(plainBytes);
            return AesGcmPrefix + Convert.ToBase64String(aesPayload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    /// <summary>将受保护载荷解密为明文密钥。异常消息绝不包含明文或载荷内容。</summary>
    public static string Unprotect(string protectedPayload)
    {
        ArgumentNullException.ThrowIfNull(protectedPayload);

        if (protectedPayload.Length == 0)
        {
            return string.Empty;
        }

        if (protectedPayload.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI 受保护的密钥只能在 Windows 上解密。");
            }

            byte[] cipherBytes = DecodeBase64Payload(protectedPayload.AsSpan(DpapiPrefix.Length));
            byte[] plainBytes = UnprotectWithDpapi(cipherBytes);
            try
            {
                return s_strictUtf8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        if (protectedPayload.StartsWith(AesGcmPrefix, StringComparison.Ordinal))
        {
            byte[] payloadBytes = DecodeBase64Payload(protectedPayload.AsSpan(AesGcmPrefix.Length));
            byte[] plainBytes = UnprotectWithAesGcm(payloadBytes);
            try
            {
                return s_strictUtf8.GetString(plainBytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        throw new CryptographicException("不受支持的密钥载荷格式。");
    }

    /// <summary>将 API Key 脱敏为前端展示用的掩码形式（例如 sk-ab...yz 或 ****）。</summary>
    public static string MaskApiKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return string.Empty;
        }

        string trimmed = apiKey.Trim();
        if (trimmed.Length <= 8)
        {
            return "****";
        }

        if (trimmed.Length == 9)
        {
            return string.Concat(
                trimmed.AsSpan(0, 2),
                "...",
                trimmed.AsSpan(trimmed.Length - 2));
        }

        return string.Concat(
            trimmed.AsSpan(0, 5),
            "...",
            trimmed.AsSpan(trimmed.Length - 2));
    }

    private static byte[] DecodeBase64Payload(ReadOnlySpan<char> base64)
    {
        try
        {
            return Convert.FromBase64String(base64.ToString());
        }
        catch (FormatException)
        {
            throw new CryptographicException("受保护的密钥载荷格式损坏。");
        }
    }

    private static byte[] ProtectWithDpapi(byte[] plainBytes)
    {
        IntPtr inputPtr = IntPtr.Zero;
        var outputBlob = default(DATA_BLOB);

        try
        {
            inputPtr = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inputPtr, plainBytes.Length);

            var inputBlob = new DATA_BLOB
            {
                cbData = plainBytes.Length,
                pbData = inputPtr
            };

            if (!CryptProtectData(
                ref inputBlob,
                KeyDescription,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob))
            {
                int win32Error = Marshal.GetLastWin32Error();
                throw new CryptographicException($"Windows DPAPI 加密失败（错误码 0x{win32Error:X8}）。");
            }

            if (outputBlob.cbData <= 0 || outputBlob.pbData == IntPtr.Zero)
            {
                throw new CryptographicException("Windows DPAPI 加密返回了空结果。");
            }

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                ZeroUnmanagedMemory(inputPtr, plainBytes.Length);
                Marshal.FreeHGlobal(inputPtr);
            }

            if (outputBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static byte[] UnprotectWithDpapi(byte[] cipherBytes)
    {
        if (cipherBytes.Length == 0)
        {
            return Array.Empty<byte>();
        }

        IntPtr inputPtr = IntPtr.Zero;
        var outputBlob = default(DATA_BLOB);

        try
        {
            inputPtr = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inputPtr, cipherBytes.Length);

            var inputBlob = new DATA_BLOB
            {
                cbData = cipherBytes.Length,
                pbData = inputPtr
            };

            if (!CryptUnprotectData(
                ref inputBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob))
            {
                int win32Error = Marshal.GetLastWin32Error();
                throw new CryptographicException($"Windows DPAPI 解密失败（错误码 0x{win32Error:X8}）。");
            }

            if (outputBlob.cbData < 0 || (outputBlob.cbData > 0 && outputBlob.pbData == IntPtr.Zero))
            {
                throw new CryptographicException("Windows DPAPI 解密返回了无效缓冲区。");
            }

            if (outputBlob.cbData == 0)
            {
                return Array.Empty<byte>();
            }

            byte[] plainBytes = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, plainBytes, 0, outputBlob.cbData);
            return plainBytes;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (outputBlob.pbData != IntPtr.Zero)
            {
                ZeroUnmanagedMemory(outputBlob.pbData, outputBlob.cbData);
                LocalFree(outputBlob.pbData);
            }
        }
    }

    private static byte[] ProtectWithAesGcm(byte[] plainBytes)
    {
        byte[] key = ResolveFallbackAesKey();
        byte[] payload = new byte[NonceSize + TagSize + plainBytes.Length];
        try
        {
            Span<byte> nonce = payload.AsSpan(0, NonceSize);
            Span<byte> tag = payload.AsSpan(NonceSize, TagSize);
            Span<byte> ciphertext = payload.AsSpan(NonceSize + TagSize, plainBytes.Length);

            RandomNumberGenerator.Fill(nonce);
            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Encrypt(nonce, plainBytes, ciphertext, tag);
            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] UnprotectWithAesGcm(byte[] payloadBytes)
    {
        if (payloadBytes.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("AES-GCM 密钥载荷长度无效。");
        }

        byte[] key = ResolveFallbackAesKey();
        byte[] plainBytes = new byte[payloadBytes.Length - NonceSize - TagSize];
        try
        {
            ReadOnlySpan<byte> nonce = payloadBytes.AsSpan(0, NonceSize);
            ReadOnlySpan<byte> tag = payloadBytes.AsSpan(NonceSize, TagSize);
            ReadOnlySpan<byte> ciphertext = payloadBytes.AsSpan(NonceSize + TagSize);

            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Decrypt(nonce, ciphertext, tag, plainBytes);
            return plainBytes;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            throw new CryptographicException("AES-GCM 密钥解密失败。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] ResolveFallbackAesKey()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                localAppData = Path.Combine(userProfile, ".local", "share");
            }

            string directory = Path.Combine(localAppData, BDToolIdentity.ProductName);
            Directory.CreateDirectory(directory);
            string keyPath = Path.Combine(directory, ".secret-master.key");

            if (File.Exists(keyPath))
            {
                byte[] existing = File.ReadAllBytes(keyPath);
                if (existing.Length == KeySize)
                {
                    return existing;
                }

                CryptographicOperations.ZeroMemory(existing);
            }

            byte[] generated = RandomNumberGenerator.GetBytes(KeySize);
            try
            {
                string tempPath = Path.Combine(directory, $".secret-master.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tempPath, generated);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }

                    File.Move(tempPath, keyPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }

                return generated;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(generated);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 若用户数据目录只读，则基于当前用户与机器标识派生只读回退密钥。
            byte[] seed = s_strictUtf8.GetBytes($"{Environment.UserName}\n{Environment.MachineName}\n{KeyDescription}");
            try
            {
                return SHA256.HashData(seed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }
    }

    private static void ZeroUnmanagedMemory(IntPtr pointer, int byteLength)
    {
        for (int index = 0; index < byteLength; index++)
        {
            Marshal.WriteByte(pointer, index, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
