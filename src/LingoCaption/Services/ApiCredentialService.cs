using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>
/// 在当前用户的 LocalAppData 中通过 Windows DPAPI 加密持久化界面填写的 API 凭据。
/// </summary>
public sealed class ApiCredentialService
{
    private const int CryptProtectUiForbidden = 0x01;
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("LingoCaption.ApiCredentials.v1");

    private readonly string _credentialsPath;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public ApiCredentialService(string? credentialsPath = null)
    {
        _credentialsPath = credentialsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LingoCaption",
            "credentials.dat");
    }

    /// <summary>本机是否已存在通过界面保存的加密凭据文件。</summary>
    public bool HasSavedCredentials => File.Exists(_credentialsPath);

    public ApiCredentials Load()
    {
        if (!File.Exists(_credentialsPath))
        {
            return ApiCredentials.Empty;
        }

        byte[]? protectedBytes;
        try
        {
            protectedBytes = File.ReadAllBytes(_credentialsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "无法读取本机保存的 API 凭据文件，请在“API 配置”中重新保存或清除。",
                ex);
        }

        if (protectedBytes.Length == 0)
        {
            throw new InvalidOperationException(
                "本机保存的 API 凭据文件为空或已损坏，请在“API 配置”中重新保存或清除。");
        }

        byte[]? plaintext = null;
        try
        {
            plaintext = UnprotectBytes(protectedBytes);
            var stored = JsonSerializer.Deserialize<StoredApiCredentials>(plaintext, _jsonOptions);
            if (stored is null)
            {
                throw new InvalidOperationException(
                    "本机保存的 API 凭据内容无效，请在“API 配置”中重新保存或清除。");
            }

            return new ApiCredentials(
                stored.ApiKey?.Trim() ?? string.Empty,
                stored.Endpoint?.Trim() ?? string.Empty);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new InvalidOperationException(
                "本机保存的 API 凭据无法解密或已损坏，请在“API 配置”中重新保存或清除。",
                ex);
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    public void Save(ApiCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var apiKey = credentials.ApiKey?.Trim() ?? string.Empty;
        var endpoint = credentials.Endpoint?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(apiKey) && string.IsNullOrEmpty(endpoint))
        {
            Clear();
            return;
        }

        var directory = Path.GetDirectoryName(_credentialsPath)
            ?? throw new InvalidOperationException("无法确定 API 凭据保存目录。");
        Directory.CreateDirectory(directory);

        var stored = new StoredApiCredentials
        {
            ApiKey = apiKey,
            Endpoint = endpoint
        };

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(stored, _jsonOptions);
        var temporaryPath = Path.Combine(directory, $"credentials.{Guid.NewGuid():N}.tmp");
        try
        {
            var protectedBytes = ProtectBytes(plaintext);
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, _credentialsPath, overwrite: true);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("加密保存 API 凭据失败，请重试。", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            TryDeleteFile(temporaryPath);
        }
    }

    public void Clear()
    {
        if (File.Exists(_credentialsPath))
        {
            File.Delete(_credentialsPath);
        }
    }

    private static byte[] ProtectBytes(byte[] plaintext)
    {
        var inputHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outputBlob = default(DataBlob);
        try
        {
            var inputBlob = new DataBlob
            {
                cbData = plaintext.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DataBlob
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            if (!CryptProtectData(
                    ref inputBlob,
                    null,
                    ref entropyBlob,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (outputBlob.pbData != nint.Zero)
            {
                LocalFree(outputBlob.pbData);
            }

            entropyHandle.Free();
            inputHandle.Free();
        }
    }

    private static byte[] UnprotectBytes(byte[] protectedBytes)
    {
        var inputHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        var outputBlob = default(DataBlob);
        try
        {
            var inputBlob = new DataBlob
            {
                cbData = protectedBytes.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DataBlob
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            if (!CryptUnprotectData(
                    ref inputBlob,
                    nint.Zero,
                    ref entropyBlob,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (outputBlob.pbData != nint.Zero)
            {
                if (outputBlob.cbData > 0)
                {
                    Marshal.Copy(new byte[outputBlob.cbData], 0, outputBlob.pbData, outputBlob.cbData);
                }

                LocalFree(outputBlob.pbData);
            }

            entropyHandle.Free();
            inputHandle.Free();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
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

    private sealed class StoredApiCredentials
    {
        public string? ApiKey { get; set; }
        public string? Endpoint { get; set; }
    }
}
