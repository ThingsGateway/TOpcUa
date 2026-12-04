using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// 真实安全 TCP 验收的独立 CA、双应用身份及离线 CRL，不读写系统证书存储。
/// </summary>
internal sealed class SecurityHandshakeFixture : IDisposable
{
    /// <summary>
    /// 客户端身份不能被服务器 URI 或证书 Subject 替代。
    /// </summary>
    internal const string ClientUri = "urn:tgateway:handshake:client";

    /// <summary>
    /// 服务端在证书、OPN 和会话端点中使用同一个应用身份。
    /// </summary>
    internal const string ServerUri = "urn:tgateway:handshake:server";

    /// <summary>
    /// 本夹具拥有的 CA 身份及撤销签名来源。
    /// </summary>
    internal CertificateFixture Certificates { get; } = new();

    /// <summary>
    /// 同时用于证书和本地身份校验的固定 UTC 时钟，单调计时仍由运行时提供。
    /// </summary>
    internal TimeProvider Clock { get; } = new CertificateClock(CertificateFixture.Now);

    /// <summary>
    /// 客户端独占带私钥应用身份，测试配置只借用它。
    /// </summary>
    internal X509Certificate2 ClientCertificate { get; }

    /// <summary>
    /// 服务器独占带私钥应用身份，与客户端使用不同密钥和 SAN URI。
    /// </summary>
    internal X509Certificate2 ServerCertificate { get; }

    /// <summary>
    /// 仅信任根且不配置中间 CA，真实握手必须消费线上附带的签发链。
    /// </summary>
    internal UaCertificateValidator Validator { get; }

    /// <summary>
    /// 创建真实签发的双身份和有效完整 CRL，任何部分失败均释放已获得的句柄。
    /// </summary>
    internal SecurityHandshakeFixture()
    {
        try
        {
            ClientCertificate = Certificates.CreateApplication(ClientUri);
            try
            {
                ServerCertificate = Certificates.CreateApplication(ServerUri);
                Validator = CreateValidator();
            }
            catch
            {
                ClientCertificate.Dispose();
                throw;
            }
        }
        catch
        {
            Certificates.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 为连接双方创建相同离线校验策略，未信根分支仍保留真实签发者及有效 CRL。
    /// </summary>
    internal UaCertificateValidator CreateValidator(bool trustRoot = true)
    {
        return new UaCertificateValidator(new UaCertificateValidationOptions
        {
            TrustedCertificates = trustRoot ? new[] { Certificates.Root } : Array.Empty<X509Certificate2>(),
            RevocationLists = new ReadOnlyMemory<byte>[]
            {
                CertificateFixture.CreateCrl(Certificates.Root),
                CertificateFixture.CreateCrl(Certificates.Issuer)
            },
            TimeProvider = Clock
        });
    }

    /// <summary>
    /// 客户端完整链与预选服务器完整链均由独立 BCL 证书原文拼接。
    /// </summary>
    internal UaClientSecurityOptions ClientOptions(MessageSecurityMode mode, string policyUri = UaSecurityPolicies.Basic256Sha256)
    {
        return new UaClientSecurityOptions
        {
            SecurityMode = mode,
            SecurityPolicyUri = policyUri,
            ApplicationCertificate = ClientCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(ClientCertificate, Certificates.Issuer),
            ServerCertificate = CertificateFixture.EncodeChain(ServerCertificate, Certificates.Issuer),
            ServerApplicationUri = ServerUri,
            CertificateValidator = Validator
        };
    }

    /// <summary>
    /// 安全监听器公布完整服务器链，并显式校验客户端来源。
    /// </summary>
    internal UaServerSecurityOptions ServerOptions(MessageSecurityMode mode, bool trustClients = true,
        string policyUri = UaSecurityPolicies.Basic256Sha256)
    {
        return new UaServerSecurityOptions
        {
            SecurityMode = mode,
            SecurityPolicyUri = policyUri,
            ApplicationCertificate = ServerCertificate,
            ApplicationCertificateChain = CertificateFixture.EncodeChain(ServerCertificate, Certificates.Issuer),
            CertificateValidator = trustClients ? Validator : CreateValidator(false)
        };
    }

    /// <summary>
    /// 分配当前测试独占的环回地址，不固定公共端口或停止其他监听器。
    /// </summary>
    internal static string AllocateEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/security";
    }

    /// <summary>
    /// 回收本夹具的应用与 CA 身份，连接自身快照必须先由调用方排空。
    /// </summary>
    public void Dispose()
    {
        ClientCertificate.Dispose();
        ServerCertificate.Dispose();
        Certificates.Dispose();
    }
}
