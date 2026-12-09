using System;
using System.Buffers;
using System.Globalization;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备原本地化文本的九种分布，正式操作消费原有完整字段。</summary>
internal sealed partial class LocalizedTextDecodingBenchmarks
{
    /// <summary>文本、语言和空值按参数构造一次，保留重复及淘汰场景的顺序。</summary>
    internal void Prepare()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        for (var index = 0; index < Count; index++)
        {
            var text = Shape switch
            {
                "Empty" => default,
                "TextRepeat" => new UaLocalizedText("Alarm"),
                "LocaleRepeat" => new UaLocalizedText(null, "en-US"),
                "TextAndLocaleRepeat" => new UaLocalizedText("Alarm", "en-US"),
                "Alternating" => index % 2 == 0 ? new UaLocalizedText("Alarm", "en-US") : new UaLocalizedText("恢复", "zh-CN"),
                "CyclingThree" => new UaLocalizedText("Alarm" + (index % 3).ToString(CultureInfo.InvariantCulture), "en-US"),
                "UniqueText" => new UaLocalizedText("Alarm" + index.ToString(CultureInfo.InvariantCulture), "en-US"),
                "UniqueBoth" => new UaLocalizedText("Alarm" + index.ToString(CultureInfo.InvariantCulture), "locale" + index.ToString(CultureInfo.InvariantCulture)),
                "UnicodeRepeat" => new UaLocalizedText("设备报警😀", "zh-CN"),
                _ => throw new InvalidOperationException("Unknown localized text workload.")
            };
            writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, text));
        }
        _encoded = buffer.WrittenSpan.ToArray();
    }
}
