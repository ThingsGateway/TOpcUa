using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备重复、交替、不同命名空间和唯一节点的原始标量流。</summary>
internal sealed partial class NodeIdentityDecodingBenchmarks
{
    /// <summary>节点以本库编码一次，正式负载继续从完整 Variant 入口解码。</summary>
    internal void Prepare()
    {
        _encoded = new byte[GetBatchCount()][];
        for (var batch = 0; batch < _encoded.Length; batch++)
            _encoded[batch] = PrepareBody(batch * Count);
        _candidateBatch = 0;
    }

    /// <summary>各批仅在准备阶段编码，运行窗口不创建测试数据或使用官方实现。</summary>
    private byte[] PrepareBody(int firstIdentity)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < Count; index++)
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, CreateInputNode(firstIdentity + index)));
        return buffer.WrittenSpan.ToArray();
    }
}
