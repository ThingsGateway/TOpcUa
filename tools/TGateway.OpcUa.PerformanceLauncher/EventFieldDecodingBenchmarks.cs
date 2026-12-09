using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>为原事件解码操作准备六字段标量序列。</summary>
internal sealed partial class EventFieldDecodingBenchmarks
{
    /// <summary>来源节点与原事件正文使用相同的业务命名空间。</summary>
    private readonly UaNodeId _source = new("History.Events", ModelNamespaceIndex);

    /// <summary>事件 ID、来源、时间、消息和严重度保持原操作的顺序与分布。</summary>
    internal void Prepare()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < Count; index++)
        {
            writer.WriteVariant(new UaVariant(UaBuiltInType.ByteString, EventId(index)));
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType));
            writer.WriteVariant(new UaVariant(UaBuiltInType.NodeId, _source));
            writer.WriteVariant(UaVariant.FromDateTime(DateTime.UnixEpoch.AddSeconds(index)));
            writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(Message(index))));
            writer.WriteVariant(UaVariant.FromUInt16((ushort)(index + UaEvent.MinimumSeverity)));
        }
        _encoded = buffer.WrittenSpan.ToArray();
    }
}
