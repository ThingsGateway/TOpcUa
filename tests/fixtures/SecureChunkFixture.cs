using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// 管理公开测试身份与分块实例，测试结束时排空全部实例；不修改产品内部状态或证书库。
/// </summary>
internal sealed class SecureChunkFixture : IDisposable
{
    /// <summary>
    /// 分块验收允许真实正文超过固定头长度，仍限制在可快速执行的独立测试预算内。
    /// </summary>
    private const int MaximumBodyLength = 64 * 1024;

    /// <summary>
    /// 当前消费者独占的黄金文档，避免测试修改污染其它执行。
    /// </summary>
    private readonly JsonDocument _vectors = SecurityVectors.ReadSecureChunks();

    /// <summary>
    /// 2048 位客户端公开夹具，拥有私钥但不表示已通过产品信任策略。
    /// </summary>
    private readonly X509Certificate2 _clientCertificate;

    /// <summary>
    /// 4096 位服务端夹具，用于发现双方密钥尺寸及扩展填充混淆。
    /// </summary>
    private readonly X509Certificate2 _serverCertificate;

    /// <summary>
    /// 仅跟踪当前测试自己创建的实例，失败退出也要释放 RSA 和派生材料。
    /// </summary>
    private readonly List<UaSecureConversation> _conversations = new();

    /// <summary>
    /// 完整期望和线编号均来自独立固定向量，不从待测结果反推。
    /// </summary>
    internal JsonElement Data => _vectors.RootElement;

    /// <summary>
    /// 建立自有身份句柄，DER 和私钥匹配由 BCL 在组合时检查。
    /// </summary>
    internal SecureChunkFixture()
    {
        _clientCertificate = ReadCertificate("client");
        try
        {
            _serverCertificate = ReadCertificate("server");
        }
        catch
        {
            _clientCertificate.Dispose();
            _vectors.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 通过真实内部通道契约选择方向和模式，正常情况下安装固定 nonce 对应的双方向材料。
    /// </summary>
    internal UaSecureConversation Create(bool isClient, MessageSecurityMode mode, bool installKeys = true,
        int maximumMessageLength = MaximumBodyLength, UaRsaSecurityPolicy? policy = null)
    {
        var protection = new UaRsaSha256Protection(mode, Certificate(isClient), Certificate(!isClient), policy: policy);
        var conversation = Track(new UaSecureConversation(maximumMessageLength, protection));
        if (installKeys)
        {
            InstallKeys(conversation, isClient);
        }
        return conversation;
    }

    /// <summary>
    /// None 回归只使用已存在的生产契约，可与同一测试程序集中的改前 DLL 对照。
    /// </summary>
    internal UaSecureConversation CreateNone(int maximumMessageLength = MaximumBodyLength)
    {
        return Track(new UaSecureConversation(maximumMessageLength));
    }

    /// <summary>
    /// 在固定身份上安装已知 nonce，用于握手后安装及失败替换验证。
    /// </summary>
    internal void InstallKeys(UaSecureConversation conversation, bool isClient)
    {
        conversation.InstallKeys(SecurityVectors.Hex(Data, "clientNonce"), SecurityVectors.Hex(Data, "serverNonce"), isClient);
    }

    /// <summary>
    /// 获取夹具证书供独立 BCL 解码或非法配置检查，调用方不释放此借用对象。
    /// </summary>
    internal X509Certificate2 Certificate(bool isClient)
    {
        return isClient ? _clientCertificate : _serverCertificate;
    }

    /// <summary>
    /// 每次返回新的黄金字节，允许负向用例改写自己的输入副本。
    /// </summary>
    internal byte[] Bytes(string section, string field)
    {
        return SecurityVectors.Hex(Data.GetProperty(section), field);
    }

    /// <summary>
    /// 仅使用 BCL 解开产品的随机 OAEP 输出并验证完整签名，不调用待测密码或消息解码器。
    /// </summary>
    internal byte[] DecodeOpenWithBcl(byte[] wire, bool isClient, string vector)
    {
        var section = Data.GetProperty(vector);
        var headerLength = section.GetProperty("headerLength").GetInt32();
        var cipherBlock = section.GetProperty("cipherBlockLength").GetInt32();
        var plainBlock = section.GetProperty("plainBlockLength").GetInt32();
        if (wire.Length <= headerLength || (wire.Length - headerLength) % cipherBlock != 0)
        {
            throw new InvalidOperationException("The independent OPN decoder received invalid ciphertext blocks.");
        }
        var plaintext = new byte[(wire.Length - headerLength) / cipherBlock * plainBlock];
        using var privateKey = Certificate(!isClient).GetRSAPrivateKey()!;
        for (var offset = headerLength; offset < wire.Length; offset += cipherBlock)
        {
            var block = privateKey.Decrypt(wire.AsSpan(offset, cipherBlock).ToArray(), RSAEncryptionPadding.OaepSHA1);
            if (block.Length != plainBlock)
            {
                throw new InvalidOperationException("The independent OPN decoder received a short plaintext block.");
            }
            block.CopyTo(plaintext, (offset - headerLength) / cipherBlock * plainBlock);
            CryptographicOperations.ZeroMemory(block);
        }
        using var publicKey = Certificate(isClient).GetRSAPublicKey()!;
        var signatureLength = publicKey.KeySize / 8;
        var signed = new byte[headerLength + plaintext.Length - signatureLength];
        wire.AsSpan(0, headerLength).CopyTo(signed);
        plaintext.AsSpan(0, plaintext.Length - signatureLength).CopyTo(signed.AsSpan(headerLength));
        if (!publicKey.VerifyData(signed, plaintext.AsSpan(plaintext.Length - signatureLength), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new InvalidOperationException("The independent OPN signature check failed.");
        }
        return plaintext;
    }

    /// <summary>
    /// 通道线编号是测试数据；所有实例从相同编号开始可检测跨实例共享状态。
    /// </summary>
    private UaSecureConversation Track(UaSecureConversation conversation)
    {
        _conversations.Add(conversation);
        conversation.ChannelId = Data.GetProperty("channelId").GetUInt32();
        conversation.TokenId = Data.GetProperty("tokenId").GetUInt32();
        return conversation;
    }

    /// <summary>
    /// 从固定 DER 与公开 PEM 私钥创建可释放证书，不通过反射或系统信任库加载。
    /// </summary>
    private X509Certificate2 ReadCertificate(string name)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(SecurityVectors.Hex(Data, name + "Certificate"));
        using var key = RSA.Create();
        key.ImportFromPem(Data.GetProperty(name + "PrivateKey").GetString());
        return certificate.CopyWithPrivateKey(key);
    }

    /// <summary>
    /// 先结束当前测试的通道，再释放证书和文档，不清理其它实例或外部资源。
    /// </summary>
    public void Dispose()
    {
        foreach (var conversation in _conversations)
        {
            conversation.Clear();
        }
        _clientCertificate.Dispose();
        _serverCertificate.Dispose();
        _vectors.Dispose();
    }
}
