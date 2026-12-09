using System;
using System.Buffers;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备原 Unicode 字段分布，正式操作仍逐字段进行真实解码。</summary>
internal sealed partial class UnicodeDecodingBenchmarks
{
    /// <summary>输入包含空值、ASCII、多字节字符和代理对，固定字段数由原负载提供。</summary>
    internal void Prepare()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < FieldCount; index++)
        {
            var value = Shape switch
            {
                "AsciiRepeat" => "Tag.Value",
                "AsciiUnique" => "Tag." + index,
                "CjkRepeat" => "设备.温度",
                "UnicodeAlternating" => index % 2 == 0 ? "设备.温度" : "来源.压力",
                "EmojiRepeat" => "温度😀",
                "LongUnicodeRepeat" => new string('温', 127) + "😀尾",
                "UnicodeUnique" => "设备." + index,
                "MixedUnicode" => (index % 6) switch { 0 => null, 1 => "", 2 or 3 => "中文.变量", _ => "温度😀" },
                _ => throw new InvalidOperationException("Unknown Unicode workload.")
            };
            writer.WriteString(value);
        }
        _encoded = buffer.WrittenSpan.ToArray();
    }
}
