using System;
using System.Text.Json;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// NUnit 与原生验收宿主读取同一份独立黄金数据，不在执行时用待测实现重新计算期望。
/// </summary>
internal static class SecurityVectors
{
    /// <summary>
    /// 每个消费者拥有并释放自己的只读 JSON 文档；嵌入资源不依赖工作目录或外部文件。
    /// </summary>
    internal static JsonDocument Read()
    {
        using var stream = typeof(SecurityVectors).Assembly.GetManifestResourceStream("Basic256Sha256Vectors.json")
            ?? throw new InvalidOperationException("The independent security vectors resource is missing.");
        return JsonDocument.Parse(stream);
    }

    /// <summary>
    /// 完整消息向量由独立 Node/OpenSSL 生成，原生与托管消费者读取同一份固定资源。
    /// </summary>
    internal static JsonDocument ReadSecureChunks()
    {
        using var stream = typeof(SecurityVectors).Assembly.GetManifestResourceStream("SecureChunksVectors.json")
            ?? throw new InvalidOperationException("The independent secure chunk vectors resource is missing.");
        return JsonDocument.Parse(stream);
    }

    /// <summary>
    /// 现代策略的 Node/OpenSSL 与 NIST 黄金字节在构建时嵌入，原生进程同样不需要外部路径。
    /// </summary>
    internal static JsonDocument ReadRsaPolicies()
    {
        using var stream = typeof(SecurityVectors).Assembly.GetManifestResourceStream("RsaSha256PoliciesVectors.json")
            ?? throw new InvalidOperationException("The independent RSA policy vectors resource is missing.");
        return JsonDocument.Parse(stream);
    }

    /// <summary>
    /// 十六进制黄金字节按请求独立分配，负向测试改动不会污染其它用例。
    /// </summary>
    internal static byte[] Hex(JsonElement section, string name)
    {
        return Convert.FromHexString(section.GetProperty(name).GetString()
            ?? throw new InvalidOperationException("An independent security vector is null."));
    }
}
