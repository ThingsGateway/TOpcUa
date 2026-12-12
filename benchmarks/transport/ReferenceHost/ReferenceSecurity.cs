using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方宿主从相同夹具加载应用身份，并通过官方信任库和签名实现验证对端。</summary>
internal sealed class ReferenceSecurity : IDisposable
{
    /// <summary>所选策略固定于宿主生命周期，不从发现结果降低安全等级。</summary>
    private readonly TransportSecurity _settings;

    /// <summary>自有证书库按客户端或服务端分开，关闭连接后释放借出的证书。</summary>
    private readonly bool _server;

    /// <summary>应用私钥由本宿主持有，通道和会话只借用此身份。</summary>
    internal OfficialCertificate LocalCertificate { get; }

    /// <summary>精确信任的对端叶证书也用于核对发现及会话身份。</summary>
    internal OfficialCertificate PeerCertificate { get; }

    /// <summary>两种标准会话角色使用同一业务权限，修改声明始终保留恢复权限。</summary>
    internal static ArrayOf<RolePermissionType> Permissions(bool read, bool write)
    {
        var permissions = PermissionType.Browse | PermissionType.ReadRolePermissions | PermissionType.WriteRolePermissions;
        if (read) permissions |= PermissionType.Read;
        if (write) permissions |= PermissionType.Write;
        return new[]
        {
            new RolePermissionType { RoleId = ObjectIds.WellKnownRole_Anonymous, Permissions = (uint)permissions },
            new RolePermissionType { RoleId = ObjectIds.WellKnownRole_AuthenticatedUser, Permissions = (uint)permissions }
        };
    }

    /// <summary>官方提供器拥有用户私钥，缓存的身份只在当前独立客户端进程中复用。</summary>
    private UserIdentity? _userIdentity;

    /// <summary>官方角色目录保持独占，避免两进程并发修改同一信任库。</summary>
    internal string StoreRoot => Path.Combine(_settings.PkiDirectory!, _server ? "official-server" : "official-client");

    /// <summary>配置查询与生成夹具复用相同主题，实际签名仍由官方密码实现处理。</summary>
    internal ArrayOf<CertificateIdentifier> Identifiers => new[] { new CertificateIdentifier
    {
        StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(StoreRoot, "own"),
        SubjectName = TransportCertificates.Subject(_server), CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
    } };

    /// <summary>读取本角色私钥和对端公钥，部分初始化失败也释放已创建的证书。</summary>
    internal ReferenceSecurity(TransportSecurity settings, bool server)
    {
        _settings = settings;
        _server = server;
        LocalCertificate = new OfficialCertificate(File.ReadAllBytes(Path.Combine(settings.PkiDirectory!, server ? "server.pfx" : "client.pfx")),
            (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        try { PeerCertificate = new OfficialCertificate(File.ReadAllBytes(Path.Combine(settings.PkiDirectory!, server ? "client.der" : "server.der"))); }
        catch { LocalCertificate.Dispose(); throw; }
    }

    /// <summary>仅安装当前应用及准确的对端叶，不开启自动接受未知证书。</summary>
    internal async ValueTask InitializeStoresAsync(ReferenceTelemetry telemetry, CancellationToken cancellationToken)
    {
        using var own = new DirectoryCertificateStore(telemetry);
        own.Open(Path.Combine(StoreRoot, "own"));
        using (var existing = await own.FindByThumbprintAsync(LocalCertificate.Thumbprint, cancellationToken))
            if (existing.Count == 0) await own.AddAsync(LocalCertificate, ct: cancellationToken);
        using var trusted = new DirectoryCertificateStore(telemetry);
        trusted.Open(Path.Combine(StoreRoot, "trusted"));
        using (var existing = await trusted.FindByThumbprintAsync(PeerCertificate.Thumbprint, cancellationToken))
            if (existing.Count == 0) await trusted.AddAsync(PeerCertificate, ct: cancellationToken);
        if (HostingContract.UsesTls)
        {
            using var https = new DirectoryCertificateStore(telemetry);
            https.Open(Path.Combine(StoreRoot, "trustedHttps"));
            using (var existing = await https.FindByThumbprintAsync(PeerCertificate.Thumbprint, cancellationToken))
                if (existing.Count == 0) await https.AddAsync(PeerCertificate, ct: cancellationToken);
        }
        if (_settings.Identity == "Certificate")
        {
            using var user = _server
                ? new OfficialCertificate(File.ReadAllBytes(Path.Combine(_settings.PkiDirectory!, "user.der")))
                : new OfficialCertificate(File.ReadAllBytes(Path.Combine(_settings.PkiDirectory!, "user.pfx")),
                    (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            using var store = new DirectoryCertificateStore(telemetry);
            store.Open(_server ? Path.Combine(StoreRoot, "trustedUser") : Path.Combine(_settings.PkiDirectory!, "official-user"));
            using (var existing = await store.FindByThumbprintAsync(user.Thumbprint, cancellationToken))
                if (existing.Count == 0) await store.AddAsync(user, ct: cancellationToken);
        }
    }

    /// <summary>用户名令牌由官方处理器加密，用户证书由官方提供器签署服务器当前挑战。</summary>
    internal async ValueTask<(ExtensionObject Token, SignatureData Signature)> CreateUserTokenAsync(UserTokenPolicy policy,
        ByteString nonce, ApplicationConfiguration configuration, IServiceMessageContext context, CancellationToken cancellationToken)
    {
        var effectivePolicy = string.IsNullOrEmpty(policy.SecurityPolicyUri) ? _settings.PolicyUri : policy.SecurityPolicyUri;
        if (_settings.Identity == "UserName")
        {
            var handler = new UserNameIdentityTokenHandler(TransportSecurity.UserName, TransportSecurity.Password);
            handler.UpdatePolicy(policy);
            try
            {
                await handler.EncryptAsync(PeerCertificate, nonce.ToArray(), effectivePolicy, context, ct: cancellationToken);
                return (new ExtensionObject(handler.Token), new SignatureData());
            }
            finally
            {
                if (handler.DecryptedPassword != null) CryptographicOperations.ZeroMemory(handler.DecryptedPassword);
            }
        }
        if (_settings.Identity == "Certificate")
        {
            if (_userIdentity == null)
            {
                using var user = new OfficialCertificate(File.ReadAllBytes(Path.Combine(_settings.PkiDirectory!, "user.der")));
                _userIdentity = await UserIdentity.CreateAsync(new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(_settings.PkiDirectory!, "official-user"),
                    Thumbprint = user.Thumbprint
                }, new CertificatePasswordProvider(), configuration.CertificateManager.CertificateProvider, cancellationToken);
            }
            var handler = _userIdentity.TokenHandler;
            handler.UpdatePolicy(policy);
            var signature = await handler.SignAsync(Utils.Append(PeerCertificate.RawData, nonce.ToArray()), effectivePolicy, cancellationToken);
            return (new ExtensionObject(handler.Token), signature);
        }
        return (new ExtensionObject(new AnonymousIdentityToken { PolicyId = policy.PolicyId }), new SignatureData());
    }

    /// <summary>先验证会话中的服务器身份及签名，再用官方算法签署服务器的新挑战。</summary>
    internal SignatureData CreateClientSignature(CreateSessionResponse created, byte[] clientNonce)
    {
        if (!_settings.IsProtected) return new SignatureData();
        if (!created.ServerCertificate.Memory.Span.SequenceEqual(PeerCertificate.RawData)
            || created.ServerNonce.Length < TransportContract.SessionNonceLength
            || !SecurityPolicies.Default.VerifySignatureData(created.ServerSignature, _settings.PolicyUri, PeerCertificate,
                Utils.Append(LocalCertificate.RawData, clientNonce)))
            throw new InvalidOperationException("The server session certificate, nonce or application signature is invalid.");
        return SecurityPolicies.Default.CreateSignatureData(_settings.PolicyUri, LocalCertificate,
            Utils.Append(created.ServerCertificate.ToArray(), created.ServerNonce.ToArray()));
    }

    /// <summary>官方应用及通道完成释放后关闭本地和对端证书句柄。</summary>
    public void Dispose()
    {
        PeerCertificate.Dispose();
        LocalCertificate.Dispose();
    }
}
