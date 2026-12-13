using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TOpcUa;

/// <summary>宿主TLS回调确认的固定通道双叶，用于增强会话证明；只持有公共副本，不接管证书私钥或HTTP连接池。</summary>
public sealed class UaHttpsTlsBinding
{
    /// <summary>实际UA入口固定完整路径和查询，不能借其它端点的TLS成功结果签署会话。</summary>
    private readonly Uri _endpoint;

    /// <summary>服务器实际TLS单叶与UA应用证书分别保存，后续TLS连接也必须匹配此叶。</summary>
    private readonly byte[] _serverCertificate;

    /// <summary>宿主选入TLS握手的客户端公共单叶，服务器用实际接收叶验证签名，不能以应用叶推测。</summary>
    internal byte[] ClientCertificate { get; }

    /// <summary>只有固定主机、固定叶及BCL原验证全部成功的真实宿主回调才能发布可用绑定。</summary>
    private int _validated;

    /// <summary>固定宿主实际选择的TLS双叶，不安装信任或替代平台的链、主机名及用途检查。</summary>
    public UaHttpsTlsBinding(Uri endpoint, X509Certificate2 serverCertificate, X509Certificate2 clientCertificate)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(serverCertificate);
        ArgumentNullException.ThrowIfNull(clientCertificate);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("A credential-free absolute HTTPS endpoint without a fragment is required.", nameof(endpoint));
        _endpoint = endpoint;
        if (serverCertificate.RawDataMemory.Length > UaCertificateChain.MaximumCertificateLength
            || clientCertificate.RawDataMemory.Length > UaCertificateChain.MaximumCertificateLength)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS TLS leaf exceeds its certificate byte limit.");
        _serverCertificate = serverCertificate.RawDataMemory.ToArray();
        ClientCertificate = clientCertificate.RawDataMemory.ToArray();
    }

    /// <summary>接入宿主的真实TLS验证回调；任何基础验证错误都拒绝，成功后才允许增强会话使用通道叶。</summary>
    public bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors != SslPolicyErrors.None || certificate == null) return false;
        var host = sender switch
        {
            SslStream stream => stream.TargetHostName,
            HttpRequestMessage request when request.RequestUri == _endpoint => request.RequestUri.IdnHost,
            _ => null
        };
        if (!string.Equals(host, _endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)) return false;
        ReadOnlyMemory<byte> supplied = certificate is X509Certificate2 leaf ? leaf.RawDataMemory : certificate.GetRawCertData();
        if (!supplied.Span.SequenceEqual(_serverCertificate)) return false;
        Volatile.Write(ref _validated, 1);
        return true;
    }

    /// <summary>配置归属在发出HTTP前检查，不把同主机其它路径或后继地址隐式当成当前入口。</summary>
    internal void ValidateEndpoint(Uri endpoint)
    {
        if (endpoint != _endpoint)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The HTTPS TLS binding belongs to a different endpoint.");
    }

    /// <summary>发现请求已建立真正TLS后才能签会话，未接回调的宿主不能用手工配置叶冒充已观察的通道身份。</summary>
    internal ReadOnlyMemory<byte> ServerCertificate
    {
        get
        {
            if (Volatile.Read(ref _validated) == 0)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The HTTPS host has not validated the pinned TLS channel certificate.");
            return _serverCertificate;
        }
    }
}
