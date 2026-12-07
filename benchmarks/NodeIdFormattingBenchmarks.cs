using System;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 比较两侧公开节点文本入口，节点构造与全文等价检查位于计量之外。
/// </summary>
[MemoryDiagnoser]
public class NodeIdFormattingBenchmarks
{
    /// <summary>四种节点身份分别覆盖零与最大命名空间，Opaque 另外覆盖一千字节正文。</summary>
    [Params("Numeric0", "NumericNs", "String0", "StringNs", "Guid0", "GuidNs", "Opaque0", "OpaqueNs", "Opaque1024_0", "Opaque1024_Ns")]
    public string Shape { get; set; } = null!;

    /// <summary>新库保持原有强类型节点，不在计量内执行解析。</summary>
    private UaNodeId _value;

    /// <summary>官方节点从相同规范文本独立构造，保留官方的正常文本输出成本。</summary>
    private Opc.Ua.NodeId _official;

    /// <summary>固定真实加载的程序集，并逐字比较完整文本及重新解析后的身份。</summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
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
        var text = prefix + body;
        _value = UaNodeId.Parse(text);
        _official = Opc.Ua.NodeId.Parse(text);
        if (FoundationFormat() != text || OfficialFormat() != text || UaNodeId.Parse(FoundationFormat()) != _value)
            throw new InvalidOperationException("Formatted NodeId does not match the canonical input.");
    }

    /// <summary>返回新库的最终自有字符串，包含完成格式化的全部分配。</summary>
    [Benchmark]
    public string FoundationFormat() => _value.ToString();

    /// <summary>官方输出同样是完整且独占的文本，禁止用缓存文本替代正常调用。</summary>
    [Benchmark(Baseline = true)]
    public string OfficialFormat() => _official.ToString();
}
