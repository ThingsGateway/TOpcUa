using System.Collections.Generic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace TOpcUa.Https;

/// <summary>固定端点的原生 HTTP/1.1 连接预算和 TLS 信任；证书由调用方拥有，须晚于连接池释放。</summary>
public sealed record UaHttpsConnectionOptions
{
    /// <summary>WebApi仅允许固定服务基路径下的标准POST路由，普通消息仍要求完整端点准确相等。</summary>
    public UaHttpServiceMapping ServiceMapping { get; init; }

    /// <summary>包含未读完响应的最大连接数，排队等待计入上层操作的总期限。</summary>
    public int MaximumConnections { get; init; } = 4;

    /// <summary>附加认证等请求头，建池时复制；主机、内容类型及报文分帧头由连接池维护。</summary>
    public IReadOnlyDictionary<string, string>? RequestHeaders { get; init; }

    /// <summary>可选离线信任根，仅影响本连接池，仍校验服务器用途、有效期及平台主机名。</summary>
    public X509Certificate2? TrustedRoot { get; init; }

    /// <summary>唯一可选 mTLS 客户端身份，私钥及证书不随连接池释放。</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>通过TLS链及主机检查后执行附加固定叶或通道绑定检查，不能放行已失败的基础验证。</summary>
    public RemoteCertificateValidationCallback? ServerCertificateValidation { get; init; }

    /// <summary>显式启用在线撤销检查；离线例子保持关闭，不访问系统证书安装接口。</summary>
    public bool CheckCertificateRevocation { get; init; }
}
