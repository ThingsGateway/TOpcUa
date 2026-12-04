using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 独立宿主的标准 XML 编码入口，模型与字段全部由静态源生成分派，返回正文及值不借用输入存储。
/// </summary>
public static class UaXmlEncoding
{
    /// <summary>
    /// 显式转换标准或已注册业务扩展对象的准确 Binary/XML 身份，未知相反编码保持协议拒绝。
    /// </summary>
    public static UaExtensionObject ConvertExtension(UaExtensionObject value, byte encoding,
        UaTextEncodingContext context, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (encoding != UaExtensionObjectEncodings.Binary && encoding != UaExtensionObjectEncodings.Xml)
            throw new UaException(UaStatusCodes.BadDataEncodingInvalid, "The requested extension encoding is invalid.");
        if (value.Encoding == encoding || value.Encoding == UaExtensionObjectEncodings.None) return value;
        if (context.TryGetXmlEncoding(value.EncodingId, out var registration))
        {
            var descriptor = registration.Descriptor;
            if (value.Body == null || value.Encoding == UaExtensionObjectEncodings.Binary && value.EncodingId != descriptor.BinaryEncodingId
                || value.Encoding == UaExtensionObjectEncodings.Xml && value.EncodingId != descriptor.XmlEncodingId)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The extension encoding identity or body is invalid.");
            if (value.Encoding == UaExtensionObjectEncodings.Binary)
            {
                using var writer = new UaXmlWriter(context, limits);
                registration.Codec.WriteExtensionObject(writer, descriptor, value);
                return new UaExtensionObject(descriptor.XmlEncodingId, (byte)UaExtensionObjectEncodings.Xml, writer.GetEncodedBytes());
            }
            if (value.Encoding == UaExtensionObjectEncodings.Xml)
            {
                using var reader = new UaXmlReader(value.Body, context, limits);
                var buffer = new UaXmlBinaryBuffer(reader);
                var writer = new UaBinaryWriter(buffer, limits);
                registration.Codec.ReadExtensionObject(reader, descriptor, ref writer);
                reader.EnsureEnd();
                return new UaExtensionObject(descriptor.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, buffer.GetEncodedBytes());
            }
        }
        var model = UaMessageEncoding.DecodeExtension(value, limits, context)
            ?? throw new UaException(UaStatusCodes.BadDataEncodingUnsupported, "The requested extension encoding is not registered.");
        return encoding == UaExtensionObjectEncodings.Binary
            ? UaMessageEncoding.EncodeExtension(model, limits) : EncodeExtension(model, context, limits);
    }

    /// <summary>
    /// 标准结构转为 XML 扩展对象时使用准确 XML 编码身份，不能保留其 Binary 编码节点冒充成功。
    /// </summary>
    public static UaExtensionObject EncodeExtension(IUaEncodable value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var xmlId = UaXmlProtocolCodec.XmlEncodingForBinary(value.BinaryEncodingId);
        if (xmlId == 0)
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML extension type is not registered.");
        return new UaExtensionObject(new UaNodeId(xmlId), (byte)UaExtensionObjectEncodings.Xml, EncodeMessage(value, context, limits));
    }

    /// <summary>
    /// 使用标准根名称输出一个结构或服务，不附带 JSON 或 Binary 专有信封。
    /// </summary>
    public static byte[] EncodeMessage(IUaEncodable value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var writer = new UaXmlWriter(context, limits);
        UaXmlProtocolCodec.WriteMessage(writer, value);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 根的完整 XML 名称决定准确标准类型，输入必须恰好包含一个完整消息。
    /// </summary>
    public static IUaEncodable DecodeMessage(ReadOnlyMemory<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var reader = new UaXmlReader(input, context, limits);
        var value = UaXmlProtocolCodec.ReadMessage(reader);
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// Variant 的 Value 保存准确内置类型、数组与矩阵，不依赖调用方提供数值宽度。
    /// </summary>
    public static byte[] EncodeVariant(UaVariant value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var writer = new UaXmlWriter(context, limits);
        writer.WriteVariant("Variant", value);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 从标准 Variant 根恢复完整标量、数组或矩阵，未知类型和尾随数据明确拒绝。
    /// </summary>
    public static UaVariant DecodeVariant(ReadOnlyMemory<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var reader = new UaXmlReader(input, context, limits);
        var value = reader.ReadVariant("Variant");
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 数据值完整保存品质、载荷存在位、双时标和皮秒。
    /// </summary>
    public static byte[] EncodeDataValue(UaDataValue value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var writer = new UaXmlWriter(context, limits);
        writer.WriteDataValue("DataValue", value);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 从 DataValue 根读取独占结果，非法时标依附和重复字段不能覆盖已读状态。
    /// </summary>
    public static UaDataValue DecodeDataValue(ReadOnlyMemory<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        using var reader = new UaXmlReader(input, context, limits);
        var value = reader.ReadDataValue("DataValue");
        reader.EnsureEnd();
        return value;
    }
}
