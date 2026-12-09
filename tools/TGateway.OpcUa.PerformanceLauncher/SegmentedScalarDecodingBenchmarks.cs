using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备与原标量基准一致的输入，分段节点只在开始分析前创建。</summary>
internal sealed partial class SegmentedScalarDecodingBenchmarks
{
    /// <summary>逐字段按原始类型编码，并把完整消息切成参数指定的稳定只读段。</summary>
    internal void Prepare()
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var timestamp = new DateTime(2026, 12, 7, 8, 9, 10, DateTimeKind.Utc);
        for (var index = 0; index < Count; index++)
        {
            switch (Shape)
            {
                case "Int16": writer.WriteInt16((short)(short.MinValue + index)); break;
                case "UInt16": writer.WriteUInt16((ushort)(ushort.MaxValue - index)); break;
                case "Int32": writer.WriteInt32(int.MinValue + index); break;
                case "UInt32": writer.WriteUInt32(uint.MaxValue - (uint)index); break;
                case "Int64": writer.WriteInt64(long.MinValue + index); break;
                case "UInt64": writer.WriteUInt64(ulong.MaxValue - (uint)index); break;
                case "Float": writer.WriteFloat(index + 0.5f); break;
                case "Double": writer.WriteDouble(index + 0.5); break;
                case "DateTime": writer.WriteDateTime(timestamp.AddTicks(index)); break;
                case "Guid": writer.WriteGuid(new Guid(index, short.MinValue, short.MaxValue, 1, 2, 3, 4, 5, 6, 7, 8)); break;
                default: throw new InvalidOperationException("Unknown segmented scalar shape.");
            }
        }
        var first = new UaMessageSegment(output.WrittenMemory[..Math.Min(SegmentLength, output.WrittenCount)], 0);
        var last = first;
        for (var offset = first.Memory.Length; offset < output.WrittenCount; offset += SegmentLength)
            last = last.Append(output.WrittenMemory.Slice(offset, Math.Min(SegmentLength, output.WrittenCount - offset)));
        _sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }
}
