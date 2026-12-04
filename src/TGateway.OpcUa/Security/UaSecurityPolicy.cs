using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 源生成密码计划的共同合同；稳定参数可共享，连接私钥、握手和Token只能由保护实例拥有。
/// </summary>
internal abstract class UaSecurityPolicy
{
    /// <summary>
    /// 每个计划只编码一次标准身份，OPN比较不分配临时字符串。
    /// </summary>
    private readonly byte[] _encodedUri;

    /// <summary>
    /// 标准策略身份，不表示证书已经受信任。
    /// </summary>
    internal string Uri { get; }

    /// <summary>
    /// 借用固定的UTF8策略身份，调用方不能修改共享目录。
    /// </summary>
    internal ReadOnlySpan<byte> EncodedUri => _encodedUri;

    /// <summary>
    /// 每方向HMAC密钥的完整字节数，与签名输出长度分别配置。
    /// </summary>
    internal int SignatureKeyLength { get; }

    /// <summary>
    /// 每方向AES密钥字节数，Sign模式是否派生此段由具体协议决定。
    /// </summary>
    internal int EncryptionKeyLength { get; }

    /// <summary>
    /// 每方向派生CBC初始向量或AEAD基础nonce的字节数，消息掩码不改变原始材料。
    /// </summary>
    internal int InitializationVectorLength { get; }

    /// <summary>
    /// 对称认证码或AEAD tag的完整字节数，与签名摘要及非对称签名尺寸分别处理。
    /// </summary>
    internal int SignatureLength { get; }

    /// <summary>
    /// OPN的精确挑战或临时公钥长度，由具体策略解释内容。
    /// </summary>
    internal int NonceLength { get; }

    /// <summary>
    /// 应用会话的随机挑战下界，不能复用ECDH公钥长度。
    /// </summary>
    internal int SessionNonceLength { get; }

    /// <summary>
    /// CBC完整加密块的字节数，容量计算不需要尝试构包。
    /// </summary>
    internal int BlockLength { get; }

    /// <summary>
    /// 接收方叶证书指纹的精确字节数，不能用消息签名尺寸代替。
    /// </summary>
    internal int ThumbprintLength { get; }

    /// <summary>
    /// 固定BCL摘要选择，不经过反射算法工厂。
    /// </summary>
    internal HashAlgorithmName SignatureHash { get; }

    /// <summary>
    /// 签名和HKDF摘要尺寸独立于协商公钥及AEAD认证tag，FFDHE不能用公钥长度推算摘要。
    /// </summary>
    internal int DigestLength => SignatureHash == HashAlgorithmName.SHA384 ? 48 : SignatureHash == HashAlgorithmName.SHA1 ? 20 : 32;

    /// <summary>
    /// 应用和用户SignatureData使用的标准算法身份。
    /// </summary>
    internal string SignatureUri { get; }

    /// <summary>
    /// 认证加密策略即使在Sign模式也派生加密密钥，并启用增强通道和会话绑定。
    /// </summary>
    internal virtual bool AuthenticatedEncryption => false;

    /// <summary>
    /// 目录声明与本机密码提供者的实际能力分开，端点选择不得选入本机不可执行的策略。
    /// </summary>
    internal virtual bool IsSupported => true;

    /// <summary>
    /// 应用叶所需的用途由策略定义，ECDSA签名密钥不能被要求用于RSA密钥封装。
    /// </summary>
    internal abstract X509KeyUsageFlags ApplicationKeyUsage { get; }

    /// <summary>
    /// 只有完整源生成声明建立共享计划，参数不从网络配置自由组合。
    /// </summary>
    protected UaSecurityPolicy(string uri, int signatureKeyLength, int encryptionKeyLength, int initializationVectorLength,
        int signatureLength, int nonceLength, int sessionNonceLength, int blockLength, int thumbprintLength,
        HashAlgorithmName signatureHash, string signatureUri)
    {
        Uri = uri;
        _encodedUri = Encoding.UTF8.GetBytes(uri);
        SignatureKeyLength = signatureKeyLength;
        EncryptionKeyLength = encryptionKeyLength;
        InitializationVectorLength = initializationVectorLength;
        SignatureLength = signatureLength;
        NonceLength = nonceLength;
        SessionNonceLength = sessionNonceLength;
        BlockLength = blockLength;
        ThumbprintLength = thumbprintLength;
        SignatureHash = signatureHash;
        SignatureUri = signatureUri;
    }

    /// <summary>
    /// 已选定身份才可创建连接保护上下文，链信任仍由验证器独立完成。
    /// </summary>
    internal abstract UaMessageProtection CreateProtection(MessageSecurityMode mode, X509Certificate2 local, X509Certificate2 peer,
        ReadOnlyMemory<byte> localChain, ReadOnlyMemory<byte> peerChain);

    /// <summary>
    /// 验证证书实际公钥的算法、尺寸和曲线，不改变证书或接管其所有权。
    /// </summary>
    internal abstract void ValidateCertificateKey(X509Certificate2 certificate);

    /// <summary>
    /// 创建独立身份句柄并真实验证私钥能力，返回值必须由应用身份所有者释放。
    /// </summary>
    internal abstract X509Certificate2 CreateIdentity(X509Certificate2 certificate, X509Certificate2 publicCertificate);

    /// <summary>
    /// 按当前策略签署精确对端证书字节及会话随机挑战，不以重编码证书替换线上身份。
    /// </summary>
    internal abstract SignatureData SignApplication(X509Certificate2 certificate, ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce);

    /// <summary>
    /// 应用和用户证明都验证精确证书字节及挑战，失败不能触发身份回调。
    /// </summary>
    internal abstract void VerifyApplication(X509Certificate2 certificate, SignatureData? signature,
        ReadOnlySpan<byte> peerCertificate, ReadOnlySpan<byte> nonce);

    /// <summary>
    /// 需要会话临时密钥的用户名策略在CreateSession中请求签名公钥，RSA不增加此参数。
    /// </summary>
    internal virtual UaExtensionObject UserNameKeyRequest => default;

    /// <summary>
    /// 按实际用户策略验证响应公钥，RSA没有临时密钥且不解释无关AdditionalHeader。
    /// </summary>
    internal virtual byte[] ReadUserNameKey(UaExtensionObject header, X509Certificate2 serverCertificate) => Array.Empty<byte>();

    /// <summary>
    /// 用户名保护策略负责自己的封装算法，不能由通道调用方将ECC公钥错误传给RSA加密。
    /// </summary>
    internal abstract UserNameIdentityToken EncryptUserName(UaUserNameIdentity identity, UserTokenPolicy tokenPolicy,
        X509Certificate2 sender, ReadOnlyMemory<byte> senderChain, X509Certificate2 receiver, ReadOnlySpan<byte> nonce,
        MessageSecurityMode mode, ReadOnlySpan<byte> ephemeralKey, TimeProvider timeProvider);

    /// <summary>
    /// 完整用户秘密认证和解密通过后才调用账户验证，临时会话密钥由会话层拥有。
    /// </summary>
    internal abstract void ValidateUserName(UserNameIdentityToken token, X509Certificate2 receiver, X509Certificate2 sender,
        ReadOnlySpan<byte> nonce, UaEphemeralSessionKey? sessionKey, UaUserNameValidator validator, TimeProvider timeProvider);

    /// <summary>
    /// 通道nonce必须精确匹配所选策略且不重复；ECC点合法性随后由本代ECDH提供程序验证。
    /// </summary>
    internal void ValidateChannelNonce(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> previous = default)
    {
        if (nonce.Length != NonceLength)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The secure channel nonce must match the security policy exactly.");
        ValidateFreshNonce(nonce, previous, NonceLength);
    }

    /// <summary>
    /// 会话nonce使用自己的下界及既有有界预算，不将ECDH公钥大小施加给会话挑战。
    /// </summary>
    internal void ValidateSessionNonce(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> previous = default)
    {
        ValidateFreshNonce(nonce, previous, SessionNonceLength);
    }

    /// <summary>
    /// 检查有界、非零和新鲜性，只有认证成功后调用方才保存本轮nonce。
    /// </summary>
    private static void ValidateFreshNonce(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> previous, int minimum)
    {
        if (nonce.Length < minimum || nonce.Length > UaApplicationSignature.MaximumNonceLength)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The application nonce length does not match the security policy.");
        var combined = 0;
        foreach (var value in nonce)
            combined |= value;
        if (combined == 0 || !previous.IsEmpty && CryptographicOperations.FixedTimeEquals(nonce, previous))
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The application nonce is invalid or has been reused.");
    }

    /// <summary>
    /// 只解析真实接入通道的完整实现，未知、None和空值都不能回退为其它密码计划。
    /// </summary>
    internal static UaSecurityPolicy Resolve(string? uri)
    {
        return Find(uri)
            ?? throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The requested security policy is not implemented.");
    }

    /// <summary>
    /// 可选用户策略发现不抛出未知URI错误，调用方以标准拒绝参数回应，绝不降级为另一算法。
    /// </summary>
    internal static UaSecurityPolicy? Find(string? uri)
        => (UaSecurityPolicy?)UaRsaSecurityPolicies.Get(uri)
            ?? (UaSecurityPolicy?)UaEccSecurityPolicies.Get(uri) ?? UaRsaDhSecurityPolicies.Get(uri);
}
