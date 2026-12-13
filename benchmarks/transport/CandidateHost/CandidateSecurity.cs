using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>在基准进程内拥有应用证书句柄，向产品传入显式对端信任及所选策略。</summary>
internal sealed class CandidateSecurity : IDisposable
{
    /// <summary>私钥只从本轮证书副本载入，进程结束时释放。</summary>
    private readonly X509Certificate2 _local;

    /// <summary>发现结果必须与预选的公开证书一致。</summary>
    private readonly X509Certificate2 _peer;

    /// <summary>用户叶与应用身份分离，服务器只读取公开证书，客户端持有签名私钥。</summary>
    private readonly X509Certificate2? _user;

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
        _local = TransportCertificates.LoadPrivateCertificate(Path.Combine(settings.PkiDirectory!, server ? "server.pfx" : "client.pfx"));
        try
        {
            _peer = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(settings.PkiDirectory!, server ? "client.der" : "server.der"));
            try
            {
                _validator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { _peer } });
                if (settings.Identity == "Certificate")
                    _user = server ? X509CertificateLoader.LoadCertificateFromFile(Path.Combine(settings.PkiDirectory!, "user.der"))
                        : TransportCertificates.LoadPrivateCertificate(Path.Combine(settings.PkiDirectory!, "user.pfx"));
            }
            catch { _peer.Dispose(); throw; }
        }
        catch { _local.Dispose(); throw; }
    }

    /// <summary>保护模式只通过已校验的名称映射，不接受数值或默认回退。</summary>
    private MessageSecurityMode Mode => _settings.Mode == "Sign" ? MessageSecurityMode.Sign : MessageSecurityMode.SignAndEncrypt;

    /// <summary>客户端固定服务端 URI 和证书，产品负责实际握手、签名及响应验证。</summary>
    internal UaClient CreateClient(X509Certificate2? applicationCertificate = null) => new()
    {
        ApplicationUri = TransportContract.ClientUri,
        RequestedSessionTimeout = TransportContract.SessionTimeout,
        OperationTimeout = TransportContract.OperationTimeout,
        UserIdentity = _settings.Identity == "UserName" ? new UaUserNameIdentity
        { UserName = TransportSecurity.UserName, PasswordUtf8 = TransportSecurity.Password.ToArray() } : null,
        CertificateIdentity = _user == null ? null : new UaUserCertificateIdentity { Certificate = _user },
        Security = new UaClientSecurityOptions
        {
            SecurityMode = Mode,
            SecurityPolicyUri = _settings.PolicyUri,
            ApplicationCertificate = applicationCertificate ?? _local,
            ServerCertificate = _peer.RawDataMemory,
            ServerApplicationUri = TransportContract.ServerUri,
            CertificateValidator = _validator
        }
    };

    /// <summary>匿名和已认证角色共享业务权限，并保留线上修改角色声明所需的管理权限。</summary>
    internal static RolePermissionType[] Permissions(bool read, bool write)
    {
        var permissions = PermissionType.Browse | PermissionType.ReadRolePermissions | PermissionType.WriteRolePermissions;
        if (read) permissions |= PermissionType.Read;
        if (write) permissions |= PermissionType.Write;
        return new[]
        {
            new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = permissions },
            new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = permissions }
        };
    }

    /// <summary>服务端仅允许当前受保护端点创建会话，发现通道由产品原有规则处理。</summary>
    internal UaServerSecurityOptions CreateServerOptions() => new()
    {
        SecurityMode = Mode,
        SecurityPolicyUri = _settings.PolicyUri,
        ApplicationCertificate = _local,
        CertificateValidator = _validator
    };

    /// <summary>服务端同时执行用户叶精确匹配及产品的完整证书验证。</summary>
    internal UaUserCertificateAuthentication? CreateUserAuthentication() => _user == null ? null : new()
    {
        CertificateValidator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { _user } }),
        Validator = certificate => certificate.RawDataMemory.Span.SequenceEqual(_user.RawDataMemory.Span)
    };

    /// <summary>多会话入口按公开线上格式构造独立用户证明，所有加密及签名成本计入本次激活。</summary>
    internal (UaExtensionObject Token, SignatureData Signature) CreateUserToken(UserTokenPolicy policy, byte[] nonce)
    {
        if (_settings.Identity == "Anonymous")
            return (UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = policy.PolicyId }), new SignatureData());
        var uri = string.IsNullOrEmpty(policy.SecurityPolicyUri) ? _settings.PolicyUri : policy.SecurityPolicyUri;
        var pss = uri.EndsWith("#Aes256_Sha256_RsaPss", StringComparison.Ordinal);
        if (_settings.Identity == "Certificate")
        {
            var challenge = new byte[_peer.RawDataMemory.Length + nonce.Length];
            _peer.RawDataMemory.Span.CopyTo(challenge);
            nonce.CopyTo(challenge, _peer.RawDataMemory.Length);
            var user = _user!;
            using var key = user.GetRSAPrivateKey()!;
            return (UaMessageEncoding.EncodeExtension(new X509IdentityToken { PolicyId = policy.PolicyId, CertificateData = user.RawData }),
                new SignatureData
                {
                    Algorithm = pss ? TransportSecurity.RsaPssSha256Signature : TransportSecurity.RsaSha256Signature,
                    Signature = key.SignData(challenge, HashAlgorithmName.SHA256, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1)
                });
        }
        if (uri.EndsWith("#None", StringComparison.Ordinal))
            return (UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
            {
                PolicyId = policy.PolicyId,
                UserName = TransportSecurity.UserName,
                Password = TransportSecurity.Password.ToArray()
            }), new SignatureData());
        using var receiver = _peer.GetRSAPublicKey()!;
        var block = receiver.KeySize / 8 - (pss ? 66 : 42);
        var length = TransportSecurity.Password.Length + nonce.Length;
        var plaintext = new byte[(sizeof(int) + length) / block * block + block];
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(plaintext, length);
            TransportSecurity.Password.CopyTo(plaintext.AsSpan(sizeof(int)));
            nonce.CopyTo(plaintext, sizeof(int) + TransportSecurity.Password.Length);
            var encrypted = new byte[plaintext.Length / block * (receiver.KeySize / 8)];
            for (var offset = 0; offset < plaintext.Length; offset += block)
                receiver.Encrypt(plaintext.AsSpan(offset, block), encrypted.AsSpan(offset / block * (receiver.KeySize / 8)),
                    pss ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.OaepSHA1);
            return (UaMessageEncoding.EncodeExtension(new UserNameIdentityToken
            {
                PolicyId = policy.PolicyId,
                UserName = TransportSecurity.UserName,
                Password = encrypted,
                EncryptionAlgorithm = pss ? "http://opcfoundation.org/UA/security/rsa-oaep-sha2-256" : "http://www.w3.org/2001/04/xmlenc#rsa-oaep"
            }),
                new SignatureData());
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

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
        _user?.Dispose();
        _peer.Dispose();
        _local.Dispose();
    }
}
