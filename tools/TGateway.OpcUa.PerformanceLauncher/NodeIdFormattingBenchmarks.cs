using System;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>构造原节点格式化目录中的四类节点身份。</summary>
internal sealed partial class NodeIdFormattingBenchmarks
{
    /// <summary>节点解析只发生在准备阶段，正式调用保留完整字符串格式化成本。</summary>
    internal void Prepare()
    {
        var prefix = Shape.EndsWith("Ns", StringComparison.Ordinal) ? "ns=65535;" : string.Empty;
        var body = Shape switch
        {
            "Numeric0" or "NumericNs" => "i=4294967295",
            "String0" or "StringNs" => "s=设备;A=1🙂",
            "Guid0" or "GuidNs" => "g=00112233-4455-6677-8899-aabbccddeeff",
            "Opaque0" or "OpaqueNs" => "b=AQL/",
            "Opaque1024_0" or "Opaque1024_Ns" => "b=" + Convert.ToBase64String(new byte[1024]),
            _ => throw new InvalidOperationException("Unknown formatting workload.")
        };
        _value = UaNodeId.Parse(prefix + body);
    }
}
