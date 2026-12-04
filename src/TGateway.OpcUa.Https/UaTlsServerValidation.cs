using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa.Https;

/// <summary>HTTP 与 WebSocket 共用相同服务器 TLS 基础验证，离线根不能豁免主机名或用途。</summary>
internal static class UaTlsServerValidation
{
    /// <summary>服务器身份验证的标准 EKU，防止客户端用途证书被误当成 TLS 服务器。</summary>
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>保持平台主机名检查，只在显式根存在时重新构建链；附加验证始终最后执行。</summary>
    internal static bool Validate(object sender, X509Certificate? certificate, X509Chain? platformChain, SslPolicyErrors errors,
        X509Certificate2? trustedRoot, bool checkRevocation, RemoteCertificateValidationCallback? additionalValidation)
    {
        if (certificate == null) return false;
        if (trustedRoot == null)
            return errors == SslPolicyErrors.None && (additionalValidation?.Invoke(sender, certificate, platformChain, errors) ?? true);
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedRoot);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        if (platformChain != null)
            foreach (var element in platformChain.ChainElements) chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        errors &= ~SslPolicyErrors.RemoteCertificateChainErrors;
        if (!chain.Build(leaf)) errors |= SslPolicyErrors.RemoteCertificateChainErrors;
        return errors == SslPolicyErrors.None && (additionalValidation?.Invoke(sender, certificate, chain, errors) ?? true);
    }
}
