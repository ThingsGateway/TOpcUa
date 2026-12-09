using System;
using System.Text;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>演示可空Variant默认值省略，以及具体裸值和结构字段各自的编码规则。</summary>
internal static class SampleJsonDefaults
{
    /// <summary>以显式选项编码空GUID、最小日期和内嵌Variant，所有输出仍携带所需类型身份。</summary>
    internal static void Run()
    {
        var options = UaJsonEncodingOptions.Verbose with { EnumerationAsNumber = true, OmitDefaultVariantValues = true };
        var value = new UaVariant(UaBuiltInType.Variant, new[]
        {
            new UaVariant(UaBuiltInType.Guid, Guid.Empty),
            UaVariant.FromDateTime(default),
            UaVariant.FromInt32(0)
        }, true);
        Console.WriteLine(Encoding.UTF8.GetString(UaJsonEncoding.EncodeVariant(value, options: options)));
        var literal = new LiteralOperand { Value = new UaVariant(UaBuiltInType.Guid, Guid.Empty) };
        Console.WriteLine(Encoding.UTF8.GetString(UaJsonEncoding.EncodeMessage(literal, options: options)));
        using var writer = new UaJsonWriter(options: options);
        writer.WriteDateTime(default);
        Console.WriteLine(Encoding.UTF8.GetString(writer.GetEncodedBytes()));
    }
}
