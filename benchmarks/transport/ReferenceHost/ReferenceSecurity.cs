using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TGateway.OpcUa.TransportBenchmarks;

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
        await own.AddAsync(LocalCertificate, ct: cancellationToken);
        using var trusted = new DirectoryCertificateStore(telemetry);
        trusted.Open(Path.Combine(StoreRoot, "trusted"));
        await trusted.AddAsync(PeerCertificate, ct: cancellationToken);
    }

    /// <summary>先验证会话中的服务器身份及签名，再用官方算法签署服务器的新挑战。</summary>
    internal SignatureData CreateClientSignature(CreateSessionResponse created, byte[] clientNonce)
    {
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
