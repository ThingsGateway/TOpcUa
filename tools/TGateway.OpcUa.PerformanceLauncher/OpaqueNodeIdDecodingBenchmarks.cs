using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备连续及跨段不透明节点，保留原始正文长度和切分位置。</summary>
internal sealed partial class OpaqueNodeIdDecodingBenchmarks
{
    /// <summary>共享底层正文的消息段只在准备阶段创建，正式读取保持真实跨段路径。</summary>
    internal void Prepare()
    {
        var value = new byte[Length];
        for (var index = 0; index < value.Length; index++) value[index] = (byte)(index * 31 + 7);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(new UaNodeId(value, ushort.MaxValue));
        _wire = buffer.WrittenSpan.ToArray();
        if (Shape == "Contiguous") _sequence = new ReadOnlySequence<byte>(_wire);
        else
        {
            var split = Shape switch
            {
                "PrefixSplit" => 4,
                "BodySplit" => 32,
                "TailSplit" => _wire.Length - 1,
                _ => throw new InvalidOperationException("Unknown opaque input shape.")
            };
            var first = new UaMessageSegment(_wire.AsMemory(0, split), 0);
            var last = first.Append(_wire.AsMemory(split));
            _sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }
    }
}
