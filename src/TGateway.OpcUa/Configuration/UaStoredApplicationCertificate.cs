using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>当前证书存储合同；PFX仅由本地存储密码保护，公共链保留原顺序和编码。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UaStoredApplicationCertificate
{
    /// <summary>只接受当前格式，不把未知格式误当空配置覆盖。</summary>
    public int Version { get; init; } = 1;
    /// <summary>实际应用叶和关联私钥的PFX，读取后清理暂存字节。</summary>
    public required byte[] Pfx { get; init; }
    /// <summary>叶到根拼接DER，避免PFX集合顺序改变公开端点身份。</summary>
    public required byte[] Chain { get; init; }
    /// <summary>标准Binary信任目录正文，与应用身份处于同一原子文件；空值采用宿主初始目录。</summary>
    public byte[]? TrustList { get; init; }
    /// <summary>独立用户信任与应用目录共同原子保存，恢复时必须存在对应用户认证消费者。</summary>
    public byte[]? UserTokenTrustList { get; init; }
    /// <summary>独立TLS叶及私钥与应用身份共同原子保存，未启用HTTPS组时为空。</summary>
    public byte[]? HttpsPfx { get; init; }
    /// <summary>TLS公开链保留准确叶到根顺序，不依赖PFX集合排序。</summary>
    public byte[]? HttpsChain { get; init; }
    /// <summary>只供TLS客户端认证的独立目录，与两份身份共享同一文件提交。</summary>
    public byte[]? HttpsTrustList { get; init; }
}
