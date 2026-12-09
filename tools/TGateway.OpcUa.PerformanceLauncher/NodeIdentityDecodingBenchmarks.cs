using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备重复、交替、不同命名空间和唯一节点的原始标量流。</summary>
internal sealed partial class NodeIdentityDecodingBenchmarks
{
    /// <summary>节点以本库编码一次，正式负载继续从完整 Variant 入口解码。</summary>
    internal void Prepare()
    {
        var rotating = Shape is "GuidStreaming" or "GuidCollision" or "GuidMixed";
        _encoded = new byte[rotating ? RotationIdentityCount / Count : 1][];
        for (var batch = 0; batch < _encoded.Length; batch++)
            _encoded[batch] = PrepareBody(batch * Count);
        _candidateBatch = 0;
    }

    /// <summary>各批仅在准备阶段编码，运行窗口不创建测试数据或使用官方实现。</summary>
    private byte[] PrepareBody(int firstIdentity)
    {
        var identifier = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var other = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < Count; index++)
        {
            var node = Shape switch
            {
                "NumericRepeat" => UaNodeIds.BaseEventType,
                "StringRepeat" => new UaNodeId("History.Events", ushort.MaxValue),
                "UnicodeRepeat" => new UaNodeId("设备.事件😀", ushort.MaxValue),
                "GuidRepeat" => new UaNodeId(identifier, ushort.MaxValue),
                "GuidAlternating" => new UaNodeId(index % 2 == 0 ? identifier : other, ushort.MaxValue),
                "GuidNamespace" => new UaNodeId(identifier, index % 2 == 0 ? (ushort)1 : ushort.MaxValue),
                "GuidUnique" => new UaNodeId(new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
                "GuidStreaming" => new UaNodeId(new Guid(firstIdentity + index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
                "GuidCollision" => new UaNodeId(new Guid((firstIdentity + index) * CollisionStride,
                    1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
                "GuidMixed" => (firstIdentity + index) % 2 == 0 ? UaNodeIds.BaseEventType
                    : new UaNodeId(new Guid(firstIdentity + index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ushort.MaxValue),
                "OpaqueRepeat" => new UaNodeId(new byte[] { 1, 2, 3 }, ushort.MaxValue),
                _ => throw new InvalidOperationException("Unknown node identity workload.")
            };
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, node));
        }
        return buffer.WrittenSpan.ToArray();
    }
}
