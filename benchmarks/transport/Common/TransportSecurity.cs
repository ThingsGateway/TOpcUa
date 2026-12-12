using System;
using System.Text.Json.Serialization;

namespace TOpcUa.TransportBenchmarks;

/// <summary>固定一轮进程采用的策略和模式，证书目录只用于启动，不写入计量结果。</summary>
internal sealed record TransportSecurity(string Policy, string Mode, [property: JsonIgnore] string? PkiDirectory, string Identity = "Anonymous")
{
    /// <summary>两端固定同一独立用户名，实际密码仍通过各自实现加密与验证。</summary>
    internal const string UserName = "transport-operator";

    /// <summary>测试凭据只用于独占进程，逐字节验证完整密码。</summary>
    internal static ReadOnlySpan<byte> Password => "TransportBenchmark!2026"u8;

    /// <summary>原匿名非保护负载仍使用同一默认合同，不把环境中的其他配置带入本轮。</summary>
    internal static readonly TransportSecurity None = new("None", "None", null);

    /// <summary>经典 RSA 会话签名算法由协议 URI 标识，不能以证书摘要 OID 代替。</summary>
    internal const string RsaSha256Signature = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256";

    /// <summary>PSS 策略的应用签名使用 OPC UA 定义的 SHA256 URI。</summary>
    internal const string RsaPssSha256Signature = "http://opcfoundation.org/UA/security/rsa-pss-sha2-256";

    /// <summary>策略 URI 是线上标准身份，两个宿主分别映射到自己的协议枚举。</summary>
    public string PolicyUri { get; } = "http://opcfoundation.org/UA/SecurityPolicy#" + Policy;

    /// <summary>只有显式的 RSA 策略才建立证书和受保护通道。</summary>
    [JsonIgnore]
    public bool IsProtected => Policy != "None";

    /// <summary>在创建网络资源前拒绝缺失或混合模式，未知配置不得回退为非保护连接。</summary>
    internal static TransportSecurity FromEnvironment()
    {
        var policy = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_SECURITY_POLICY") ?? "None";
        var mode = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_SECURITY_MODE") ?? "None";
        var directory = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_PKI");
        var identity = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_IDENTITY") ?? "Anonymous";
        if (identity is not ("Anonymous" or "UserName" or "Certificate"))
            throw new ArgumentException("The requested user identity is unsupported.");
        if (policy == "None" && mode == "None" && identity == "Anonymous")
            return HostingContract.UsesTls ? new TransportSecurity(policy, mode, directory, identity) : None;
        if (policy is not ("Basic256Sha256" or "Aes128_Sha256_RsaOaep" or "Aes256_Sha256_RsaPss")
            || mode is not ("Sign" or "SignAndEncrypt") || string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Protected benchmarks require a supported RSA policy, Sign or SignAndEncrypt, and a certificate directory.");
        return new TransportSecurity(policy, mode, directory, identity);
    }
}
