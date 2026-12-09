using System;
using System.Buffers.Binary;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>读取百分比死区的当前工程范围，固定Binary正文直接取得数值，其他编码沿用完整解码。</summary>
internal static class UaEngineeringRange
{
    /// <summary>标准 Binary Range 由两个 Double 字段组成，其他长度继续执行完整扩展解码。</summary>
    private const int BinaryLength = sizeof(double) * 2;

    /// <summary>每次先读取当前授权值，独立复制两个字段后验证有限边界，正文变化立即生效。</summary>
    internal static double Read(UaNode node, UaAuthorizationContext? authorization)
    {
        var value = node.ReadAuthorized(UaAttributeIds.Value, authorization);
        if ((value.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
            throw new UaException(value.StatusCode, "The EURange property cannot be read by the current session.");
        if (value.Value is not { Type: UaBuiltInType.ExtensionObject, IsArray: false } variant
            || variant.Value is not UaExtensionObject extension)
            throw new UaException(UaStatusCodes.BadDeadbandFilterInvalid, "The EURange property does not contain valid finite bounds.");
        if (extension.Encoding == UaExtensionObjectEncodings.Binary && extension.EncodingId == UaNodeIds.RangeEncodingDefaultBinary
            && !(extension.DeferredBody is { } deferred && deferred.TryGetSequence(out _))
            && extension.EncodedBody is { Length: BinaryLength } body)
        {
            Span<byte> snapshot = stackalloc byte[BinaryLength];
            body.Span.CopyTo(snapshot);
            return GetSpan(BinaryPrimitives.ReadDoubleLittleEndian(snapshot),
                BinaryPrimitives.ReadDoubleLittleEndian(snapshot[sizeof(double)..]));
        }
        var range = UaMessageEncoding.DecodeExtension(extension) as Protocol.Range;
        if (range == null)
            throw new UaException(UaStatusCodes.BadDeadbandFilterInvalid, "The EURange property does not contain valid finite bounds.");
        return GetSpan(range.Low, range.High);
    }

    /// <summary>所有正文形式共用有限边界和跨度检查，错误模型保持原有死区错误状态。</summary>
    private static double GetSpan(double low, double high)
    {
        if (!double.IsFinite(low) || !double.IsFinite(high) || high < low || !double.IsFinite(high - low))
            throw new UaException(UaStatusCodes.BadDeadbandFilterInvalid, "The EURange property does not contain valid finite bounds.");
        return high - low;
    }
}
