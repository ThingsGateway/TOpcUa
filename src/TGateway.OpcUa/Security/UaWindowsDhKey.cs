using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// Windows CNG拥有的临时FFDHE3072私钥；原生调用由LibraryImport源生成，托管代码从不导出私有指数。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class UaWindowsDhKey : IUaFfdheKey
{
    /// <summary>
    /// CNG公钥BLOB以magic和字节长度开头，随后是等宽的大端p、g和y。
    /// </summary>
    private const int PublicHeaderLength = sizeof(uint) * 2;

    /// <summary>
    /// DH参数头先编码总长度、magic和域字节长度，随后只包含大端p和g。
    /// </summary>
    private const int ParametersHeaderLength = sizeof(uint) * 3;

    /// <summary>
    /// CNG明确使用DH算法，不能误用具有相同位数的RSA或ECDH密钥。
    /// </summary>
    private static readonly CngAlgorithm Algorithm = new("DH");

    /// <summary>
    /// 导入导出只允许公共域和公共值，私有BLOB从不进入托管内存。
    /// </summary>
    private static readonly CngKeyBlobFormat PublicBlob = new("DHPUBLICBLOB");

    /// <summary>
    /// 当前交换独占的非持久CNG密钥，不写入用户或机器密钥存储。
    /// </summary>
    private readonly CngKey _key;

    /// <summary>
    /// 公共BLOB只在生成后检查一次，后续派生仍逐次导入和验证对端公共值。
    /// </summary>
    private readonly byte[] _publicKey;

    /// <summary>
    /// 私钥操作与释放使用同一门，迟到派生不能访问已释放原生句柄。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 标记当前交换已退场，不以公开数组是否存在推断私钥仍有效。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 借用当前交换的固定公钥，调用方需要线上所有权时自行复制。
    /// </summary>
    public ReadOnlyMemory<byte> PublicKey => _publicKey;

    /// <summary>
    /// 固定标准域后创建无名称的临时密钥；任何生成、导出或域核对失败都释放私钥。
    /// </summary>
    internal UaWindowsDhKey()
    {
        var parameters = new byte[ParametersHeaderLength + UaFfdhe3072.PublicKeyLength * 2];
        BinaryPrimitives.WriteInt32LittleEndian(parameters, parameters.Length);
        "DHPM"u8.CopyTo(parameters.AsSpan(sizeof(uint)));
        BinaryPrimitives.WriteInt32LittleEndian(parameters.AsSpan(sizeof(uint) * 2), UaFfdhe3072.PublicKeyLength);
        UaFfdhe3072.Modulus.CopyTo(parameters.AsSpan(ParametersHeaderLength));
        parameters[^1] = UaFfdhe3072.Generator;
        var creation = new CngKeyCreationParameters { Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider };
        creation.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(UaFfdhe3072.PublicKeyLength * 8), CngPropertyOptions.None));
        creation.Parameters.Add(new CngProperty("DHParameters", parameters, CngPropertyOptions.None));
        _key = CngKey.Create(Algorithm, null, creation);
        try
        {
            var blob = _key.Export(PublicBlob);
            if (blob.Length != PublicHeaderLength + UaFfdhe3072.PublicKeyLength * 3)
                throw new CryptographicException("The DH provider returned an invalid public key blob length.");
            var generator = blob.AsSpan(PublicHeaderLength + UaFfdhe3072.PublicKeyLength, UaFfdhe3072.PublicKeyLength);
            if (!blob.AsSpan(0, sizeof(uint)).SequenceEqual("DHPB"u8)
                || BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(sizeof(uint))) != UaFfdhe3072.PublicKeyLength
                || !blob.AsSpan(PublicHeaderLength, UaFfdhe3072.PublicKeyLength).SequenceEqual(UaFfdhe3072.Modulus)
                || generator[..^1].IndexOfAnyExcept((byte)0) >= 0 || generator[^1] != UaFfdhe3072.Generator)
                throw new CryptographicException("The DH provider did not return the selected FFDHE3072 domain.");
            _publicKey = blob.AsSpan(PublicHeaderLength + UaFfdhe3072.PublicKeyLength * 2).ToArray();
            UaFfdhe3072.ValidatePeer(_publicKey, default);
        }
        catch
        {
            _key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 取得固定宽度大端原始共享秘密；原生TRUNCATE返回小端，因此只在独占输出中翻转一次。
    /// </summary>
    public byte[] Agree(ReadOnlySpan<byte> peer)
    {
        UaFfdhe3072.ValidatePeer(peer, _publicKey);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var blob = new byte[PublicHeaderLength + UaFfdhe3072.PublicKeyLength * 3];
            "DHPB"u8.CopyTo(blob);
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(sizeof(uint)), UaFfdhe3072.PublicKeyLength);
            UaFfdhe3072.Modulus.CopyTo(blob.AsSpan(PublicHeaderLength));
            blob[PublicHeaderLength + UaFfdhe3072.PublicKeyLength * 2 - 1] = UaFfdhe3072.Generator;
            peer.CopyTo(blob.AsSpan(PublicHeaderLength + UaFfdhe3072.PublicKeyLength * 2));
            using var remote = CngKey.Import(blob, PublicBlob, CngProvider.MicrosoftSoftwareKeyStorageProvider);
            using var localHandle = _key.Handle;
            using var peerHandle = remote.Handle;
            var status = NCryptSecretAgreement(localHandle, peerHandle, out var secret, 0);
            using (secret)
            {
                CheckStatus(status);
                var result = new byte[UaFfdhe3072.PublicKeyLength];
                try
                {
                    CheckStatus(NCryptDeriveKey(secret, "TRUNCATE", IntPtr.Zero, result, result.Length, out var written, 0));
                    if (written != result.Length)
                        throw new CryptographicException("The DH provider returned an incomplete shared secret.");
                    result.AsSpan().Reverse();
                    return result;
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(result);
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// NCrypt失败必须保留原始安全提供程序状态，不把失败当作零值共享秘密。
    /// </summary>
    private static void CheckStatus(int status)
    {
        if (status != 0)
            throw new CryptographicException(status);
    }

    /// <summary>
    /// 关闭时等待本实例私钥操作结束，重复释放不改变已借出的公开值。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _key.Dispose();
        }
    }

    /// <summary>
    /// 只把两个已拥有的密钥句柄交给原生协议，不使用反射或运行时P/Invoke代码生成。
    /// </summary>
    [LibraryImport("ncrypt.dll")]
    private static partial int NCryptSecretAgreement(SafeNCryptKeyHandle privateKey, SafeNCryptKeyHandle publicKey,
        out SafeNCryptSecretHandle secret, int flags);

    /// <summary>
    /// 原始派生直接写调用方拥有的固定数组，安全句柄贯穿整个原生调用。
    /// </summary>
    [LibraryImport("ncrypt.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptDeriveKey(SafeNCryptSecretHandle secret, string derivation, IntPtr parameters,
        [Out] byte[] output, int outputLength, out int written, int flags);
}
