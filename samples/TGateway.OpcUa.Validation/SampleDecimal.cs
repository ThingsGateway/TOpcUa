using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 独立宿主通过公开 API 保存任意精度 Decimal，源生成 codec 与真实 TCP 共同保留整数及比例。
/// </summary>
internal static class SampleDecimal
{
    /// <summary>
    /// 示例业务变量使用字符串身份，标准数据类型仍通过具名常量引用。
    /// </summary>
    private static readonly UaNodeId ValueId = new("HighPrecisionDecimal", 1);

    /// <summary>
    /// 超出 UInt64 和 CLR decimal 的精度，避免示例用普通小数掩盖整数截断。
    /// </summary>
    private static readonly BigInteger InitialInteger = (BigInteger.One << 190) + 7;

    /// <summary>
    /// 按标准 Decimal 数据类型声明可写变量，外层扩展对象使用类型自身身份。
    /// </summary>
    internal static void Install(UaServer server)
    {
        var encoded = UaMessageEncoding.EncodeExtension(new UaDecimal(InitialInteger, 12));
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "HighPrecisionDecimal"),
            new UaLocalizedText("High precision decimal"), new UaNodeId(UaDataTypeIds.Decimal),
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, encoded)), true));
    }

    /// <summary>
    /// 发现特殊内置存储，读取 XML、修改整数后写回 Binary，再由源生成静态类型核对真实已提交值。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken cancellationToken)
    {
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(new UaNodeId(UaDataTypeIds.Decimal), cancellationToken);
        if (descriptor.Kind != UaTypeKind.ScalarAlias || descriptor.EnumStorage != UaBuiltInType.ExtensionObject)
            throw new InvalidOperationException("The standard Decimal storage was not discovered.");
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                DataEncoding = new UaQualifiedName(0, UaXmlNames.DefaultXml) } }
        }, cancellationToken);
        var value = Decode(response);
        if (value.UnscaledValue != InitialInteger || value.Scale != 12)
            throw new InvalidOperationException("The Decimal XML read lost integer precision or scale.");
        var updated = UaMessageEncoding.EncodeExtension(new UaDecimal(-value.UnscaledValue, -3));
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, updated)) } }
        }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The Decimal Binary write was rejected.");
        var verified = Decode(await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken));
        if (verified.UnscaledValue != -InitialInteger || verified.Scale != -3)
            throw new InvalidOperationException("The Decimal write did not preserve the complete value.");
    }

    /// <summary>
    /// 服务和逐项结果均需成功，Binary 与 XML 根据实际编码标签交给同一源生成目录消费。
    /// </summary>
    private static UaDecimal Decode(ReadResponse response)
    {
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value?.Value is not UaExtensionObject extension
            || UaMessageEncoding.DecodeExtension(extension) is not UaDecimal value)
            throw new InvalidOperationException("The Decimal read did not return an exact standard value.");
        return value;
    }
}
