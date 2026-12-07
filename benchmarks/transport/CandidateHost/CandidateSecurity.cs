using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>在基准进程内拥有应用证书句柄，向产品传入显式对端信任及所选策略。</summary>
internal sealed class CandidateSecurity : IDisposable
{
    /// <summary>私钥只从本轮证书副本载入，进程结束时释放。</summary>
    private readonly X509Certificate2 _local;

    /// <summary>发现结果必须与预选的公开证书一致。</summary>
    private readonly X509Certificate2 _peer;

    /// <summary>不可变信任快照保持默认撤销和有效期检查。</summary>
    private readonly UaCertificateValidator _validator;

    /// <summary>宿主层选择的模式在会话创建前固定。</summary>
    private readonly TransportSecurity _settings;

    /// <summary>原始应用证书发送到每个独立会话，调用方按请求需要复制。</summary>
    internal ReadOnlyMemory<byte> Certificate => _local.RawDataMemory;

    /// <summary>加载当前角色及对端身份；构造失败仍关闭已经获得的证书句柄。</summary>
    internal CandidateSecurity(TransportSecurity settings, bool server)
    {
        _settings = settings;
        _local = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(settings.PkiDirectory!, server ? "server.pfx" : "client.pfx"),
            null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        try
        {
            _peer = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(settings.PkiDirectory!, server ? "client.der" : "server.der"));
            try { _validator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { _peer } }); }
            catch { _peer.Dispose(); throw; }
        }
        catch { _local.Dispose(); throw; }
    }

    /// <summary>保护模式只通过已校验的名称映射，不接受数值或默认回退。</summary>
    private MessageSecurityMode Mode => _settings.Mode == "Sign" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt;

    /// <summary>客户端固定服务端 URI 和证书，产品负责实际握手、签名及响应验证。</summary>
    internal UaClient CreateClient() => new()
    {
        ApplicationUri = TransportContract.ClientUri,
        Security = new UaClientSecurityOptions
        {
            SecurityMode = Mode, SecurityPolicyUri = _settings.PolicyUri, ApplicationCertificate = _local,
            ServerCertificate = _peer.RawDataMemory, ServerApplicationUri = TransportContract.ServerUri,
            CertificateValidator = _validator
        }
    };

    /// <summary>服务端仅允许当前受保护端点创建会话，发现通道由产品原有规则处理。</summary>
    internal UaServerSecurityOptions CreateServerOptions() => new()
    {
        SecurityMode = Mode, SecurityPolicyUri = _settings.PolicyUri, ApplicationCertificate = _local,
        CertificateValidator = _validator
    };

    /// <summary>手动多会话负载验证服务端应用证明，并为新会话生成独立的客户端签名。</summary>
    internal SignatureData CreateClientSignature(CreateSessionResponse created, byte[] clientNonce)
    {
        var pss = _settings.Policy == "Aes256_Sha256_RsaPss";
        var padding = pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
        var algorithm = pss ? TransportSecurity.RsaPssSha256Signature : TransportSecurity.RsaSha256Signature;
        using var publicKey = _peer.GetRSAPublicKey()!;
        using var privateKey = _local.GetRSAPrivateKey()!;
        var verification = new byte[Certificate.Length + clientNonce.Length];
        Certificate.Span.CopyTo(verification);
        clientNonce.CopyTo(verification, Certificate.Length);
        if (created.ServerCertificate == null || !created.ServerCertificate.AsSpan().SequenceEqual(_peer.RawDataMemory.Span)
            || created.ServerNonce is not { Length: >= TransportContract.SessionNonceLength }
            || created.ServerSignature?.Algorithm != algorithm || created.ServerSignature.Signature == null
            || !publicKey.VerifyData(verification, created.ServerSignature.Signature, HashAlgorithmName.SHA256, padding))
            throw new InvalidOperationException("The server session certificate, nonce or application signature is invalid.");
        var signing = new byte[created.ServerCertificate.Length + created.ServerNonce.Length];
        created.ServerCertificate.CopyTo(signing, 0);
        created.ServerNonce.CopyTo(signing, created.ServerCertificate.Length);
        return new SignatureData { Algorithm = algorithm, Signature = privateKey.SignData(signing, HashAlgorithmName.SHA256, padding) };
    }

    /// <summary>产品连接和服务器退出后再释放借出的证书来源。</summary>
    public void Dispose()
    {
        _peer.Dispose();
        _local.Dispose();
    }
}
