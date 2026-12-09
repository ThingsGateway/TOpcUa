using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>按原始字符串生命周期参数准备输入，正式循环保持独立的报文轮转位置。</summary>
internal sealed partial class StringLifetimeDecodingBenchmarks
{
    /// <summary>只编码本库输入，所有消息及其分段视图在用户开始分析前构造完成。</summary>
    internal void Prepare()
    {
        var batches = Shape == "RotatingUnique" ? RotatingValueCount / Count : 1;
        _messages = new byte[batches][];
        _sequences = new ReadOnlySequence<byte>[batches];
        for (var batch = 0; batch < batches; batch++)
        {
            var output = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(output);
            for (var index = 0; index < Count; index++) writer.WriteString(CreateText(batch, index));
            _messages[batch] = output.WrittenSpan.ToArray();
            _sequences[batch] = CreateSequence(_messages[batch]);
        }
        _foundationCursor = 0;
    }
}
