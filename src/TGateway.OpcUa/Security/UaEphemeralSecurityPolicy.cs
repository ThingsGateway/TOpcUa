using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 临时密钥协商策略共用HKDF、增强消息与用户名协议，具体策略各自负责公钥族和签名算法。
/// </summary>
internal abstract class UaEphemeralSecurityPolicy : UaSecurityPolicy
{
    /// <summary>
    /// 原生算法及命名曲线实际可用才允许建立身份，声明URI不构成可用证明。
    /// </summary>
    internal abstract override bool IsSupported { get; }

    /// <summary>
    /// 前代IKM保留完整原始协商秘密，长度不能由HKDF摘要或对称密钥尺寸推断。
    /// </summary>
    internal abstract int SharedSecretLength { get; }

    /// <summary>
    /// 认证加密选择在生成计划构造时固定，不随网络帧切换。
    /// </summary>
    internal bool UsesChaCha { get; }

    /// <summary>
    /// 只读增强合同同时控制OPN绑定、前代秘密和会话证明，CBC明确保持经典行为。
    /// </summary>
    internal override bool AuthenticatedEncryption { get; }

    /// <summary>
    /// 临时协商和签名参数来自完整生成声明，不接受端点任意拼装密码尺寸。
    /// </summary>
    protected UaEphemeralSecurityPolicy(string uri, int signatureKeyLength, int encryptionKeyLength, int ivLength,
        int signatureLength, int nonceLength, int sessionNonceLength, int blockLength, int thumbprintLength,
        HashAlgorithmName hash, string signatureUri, bool enhanced, bool usesChaCha)
        : base(uri, signatureKeyLength, encryptionKeyLength, ivLength, signatureLength, nonceLength,
            sessionNonceLength, blockLength, thumbprintLength, hash, signatureUri)
    {
        AuthenticatedEncryption = enhanced;
        UsesChaCha = usesChaCha;
    }

    /// <summary>
    /// 每代通道或每次密码封装分别取得新交换，不将应用证书私钥用于密钥协商。
    /// </summary>
    internal abstract UaEphemeralKeyExchange CreateExchange();

    /// <summary>
    /// 取得经过当前策略约束核对的独占签名句柄，调用方负责释放，不接管证书对象。
    /// </summary>
    internal abstract AsymmetricAlgorithm OpenSignatureKey(X509Certificate2 certificate, bool privateKey);

    /// <summary>
    /// 完整线签名尺寸由实际签名公钥决定，与临时协商密钥或tag尺寸分开处理。
    /// </summary>
    internal abstract int SignatureSize(AsymmetricAlgorithm key);

    /// <summary>
    /// 已有摘要直接写最终签名区，具体策略固定格式与填充，不重新拼接整个消息。
    /// </summary>
    internal abstract bool TrySignHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, Span<byte> signature, out int written);

    /// <summary>
    /// 验证精确格式的完整摘要证明，不能把错误签名解释为另一种算法或填充。
    /// </summary>
    internal abstract bool VerifyHash(AsymmetricAlgorithm key, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature);

    /// <summary>
    /// 临时公钥及用户封装使用同一签名合同，摘要在有界栈缓冲形成后直接写最终输出。
    /// </summary>
    internal bool TrySignData(AsymmetricAlgorithm key, ReadOnlySpan<byte> data, Span<byte> signature, out int written)
    {
        Span<byte> digest = stackalloc byte[DigestLength];
        using var hash = IncrementalHash.CreateHash(SignatureHash);
        hash.AppendData(data);
        hash.GetHashAndReset(digest);
        return TrySignHash(key, digest, signature, out written);
    }

    /// <summary>
    /// 私钥族独立验证已认证数据，不借用服务消息往返生成预期签名。
    /// </summary>
    internal bool VerifyData(AsymmetricAlgorithm key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureSize(key)) return false;
        Span<byte> digest = stackalloc byte[DigestLength];
        using var hash = IncrementalHash.CreateHash(SignatureHash);
        hash.AppendData(data);
        hash.GetHashAndReset(digest);
        return VerifyHash(key, digest, signature);
    }

    /// <summary>
    /// Sign的CBC只派生MAC，AEAD双模式都派生加密密钥与IV；上下文L必须等于实际输出长度。
    /// </summary>
    internal int KeyMaterialLength(MessageSecurityMode mode) => mode switch
    {
        MessageSecurityMode.Sign when !AuthenticatedEncryption => SignatureKeyLength,
        MessageSecurityMode.Sign => checked(EncryptionKeyLength + InitializationVectorLength),
        MessageSecurityMode.SignAndEncrypt => checked(SignatureKeyLength + EncryptionKeyLength + InitializationVectorLength),
        _ => throw new UaException(UaStatusCodes.BadSecurityModeRejected, "The ephemeral security policy requires Sign or SignAndEncrypt.")
    };
}
