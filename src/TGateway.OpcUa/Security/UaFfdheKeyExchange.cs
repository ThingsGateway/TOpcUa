using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// RSA-DH每代独占原生FFDHE3072私钥；协议派生、前代秘密和释放门由公共交换层管理。
/// </summary>
internal sealed class UaFfdheKeyExchange : UaEphemeralKeyExchange
{
    /// <summary>
    /// 当前交换独占平台原生私钥，CNG和OpenSSL提供程序不共享私有密钥材料。
    /// </summary>
    private readonly IUaFfdheKey _key;

    /// <summary>
    /// 原始协商公开值以固定384字节大端编码，不含可变域参数或ASN.1包装。
    /// </summary>
    internal override ReadOnlyMemory<byte> PublicKey => _key.PublicKey;

    /// <summary>
    /// 只创建当前策略的临时原生密钥，未实现的平台明确拒绝，不回退至托管私有指数运算。
    /// </summary>
    internal UaFfdheKeyExchange(UaRsaDhSecurityPolicy policy) : base(policy)
    {
        _key = CreateKey();
    }

    /// <summary>
    /// 非法公开值先由原生包装校验，provider拒绝统一为协议nonce错误且不退休现有密钥。
    /// </summary>
    protected override byte[] Agree(ReadOnlySpan<byte> peer)
    {
        try
        {
            return _key.Agree(peer);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The remote FFDHE public value could not be used for key agreement.", exception);
        }
    }

    /// <summary>
    /// 仅在公共释放门排空派生后关闭所属原生私钥，公开数组不会被改写。
    /// </summary>
    protected override void ReleaseKey() => _key.Dispose();

    /// <summary>
    /// 先按实际平台选择已实现的原生提供程序，不回退至托管私有指数运算。
    /// </summary>
    private static IUaFfdheKey CreateKey()
    {
        if (OperatingSystem.IsWindows()) return new UaWindowsDhKey();
        if (OperatingSystem.IsLinux()) return new UaOpenSslDhKey();
        throw new PlatformNotSupportedException("FFDHE3072 requires an implemented native provider on this platform.");
    }

    /// <summary>
    /// 缓存策略能力前创建真实原生私钥并完成已知公开值协商，检查结果宽度后清零秘密。
    /// </summary>
    internal static bool ProbeSupport()
    {
        try
        {
            using var key = CreateKey();
            Span<byte> peer = stackalloc byte[UaFfdhe3072.PublicKeyLength];
            peer.Clear();
            peer[^1] = UaFfdhe3072.Generator * UaFfdhe3072.Generator;
            var secret = key.Agree(peer);
            try
            {
                return secret.Length == UaFfdhe3072.PublicKeyLength;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
}
