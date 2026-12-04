using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 独立宿主的现代UA JSON入口，标准模型由源生成分派，所有返回值独立于借用输入和编码器。
/// </summary>
public static class UaJsonEncoding
{
    /// <summary>
    /// 编码标准结构或服务；根身份可由明确路由提供，嵌套抽象字段始终保留各自类型。
    /// </summary>
    public static byte[] EncodeMessage(IUaEncodable value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null,
        UaJsonEncodingOptions? options = null, bool? includeTypeId = null)
    {
        using var writer = new UaJsonWriter(context, limits, options);
        UaJsonProtocolCodec.WriteMessage(writer, value, includeTypeId);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 源生成分派使用本次独占请求头，根身份选项不影响嵌套字段的类型与编码预算。
    /// </summary>
    public static byte[] EncodeRequest(IUaServiceRequest request, RequestHeader requestHeader, UaTextEncodingContext? context = null,
        UaEncodingLimits? limits = null, UaJsonEncodingOptions? options = null, bool includeTypeId = true)
    {
        using var writer = new UaJsonWriter(context, limits, options);
        UaJsonProtocolCodec.WriteRequest(writer, request, requestHeader, includeTypeId);
        return writer.GetEncodedBytes();
    }

    /// <summary>只清理由编解码内部新建的用户秘密副本，不能用于调用方拥有的原始模型。</summary>
    internal static void ClearTemporaryIdentity(IUaEncodable value)
    {
        if (value is UserNameIdentityToken user) user.Password?.AsSpan().Clear();
        else if (value is IssuedIdentityToken issued) issued.TokenData?.AsSpan().Clear();
    }

    /// <summary>
    /// 从现代信封读取准确标准类型，未知数据类型明确拒绝，不能伪造服务成功。
    /// </summary>
    public static IUaEncodable DecodeMessage(ReadOnlySpan<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadMessage();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 以明确标准数据类型消费RawData，若正文仍带UaTypeId则必须与元数据一致。
    /// </summary>
    public static IUaEncodable DecodeMessage(ReadOnlySpan<byte> input, UaNodeId dataTypeId,
        UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadMessage(dataTypeId);
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 编码完整Variant类型、值与矩阵形状，不使用旧Type/Body格式。
    /// </summary>
    public static byte[] EncodeVariant(UaVariant value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null,
        UaJsonEncodingOptions? options = null)
    {
        using var writer = new UaJsonWriter(context, limits, options);
        writer.WriteVariant(value);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 按UaType直接恢复准确CLR存储，UInt64/Int64不经过浮点中间表示。
    /// </summary>
    public static UaVariant DecodeVariant(ReadOnlySpan<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadVariant();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// DataValue与标准服务字段使用相同模式，RawData仅省略该值自身的UaType。
    /// </summary>
    public static byte[] EncodeDataValue(UaDataValue value, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null,
        UaJsonEncodingOptions? options = null)
    {
        using var writer = new UaJsonWriter(context, limits, options);
        writer.WriteDataValue(value);
        return writer.GetEncodedBytes();
    }

    /// <summary>
    /// 没有元数据时要求非空载荷携带UaType，避免猜测RawData的数值宽度与数组形状。
    /// </summary>
    public static UaDataValue DecodeDataValue(ReadOnlySpan<byte> input, UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadDataValue();
        reader.EnsureEnd();
        return value;
    }

    /// <summary>
    /// 调用方提供RawData的准确内置类型和数组形状，恢复时沿用整条消息的预算与身份目录。
    /// </summary>
    public static UaDataValue DecodeDataValue(ReadOnlySpan<byte> input, UaBuiltInType dataType, bool isArray = false,
        UaTextEncodingContext? context = null, UaEncodingLimits? limits = null)
    {
        var reader = new UaJsonReader(input, context, limits);
        var value = reader.ReadDataValue(dataType, isArray);
        reader.EnsureEnd();
        return value;
    }
}
