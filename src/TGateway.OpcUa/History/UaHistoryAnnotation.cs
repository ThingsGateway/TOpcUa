using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 注释索引独立保留正文中的创建时间，正文仍由不可变Binary记录独占。
/// </summary>
internal sealed record UaHistoryAnnotation(DateTime AnnotationTime, UaHistoryRecord Record)
{
    /// <summary>
    /// 从独占编码正文读取组合身份，拒绝非注释和无效UTC时间，不再次观察调用方可变对象。
    /// </summary>
    internal static UaHistoryAnnotation Capture(UaDataValue value)
    {
        if (value.SourceTimestamp is not { } source || source <= DateTime.FromFileTimeUtc(0) || source.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "An annotation requires a valid UTC source timestamp.");
        var record = new UaHistoryRecord(value);
        var owned = record.Decode();
        if (owned.Value is not { IsArray: false, Type: UaBuiltInType.ExtensionObject } variant
            || variant.Value is not UaExtensionObject extension || UaMessageEncoding.DecodeExtension(extension) is not Annotation annotation)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The annotation stream requires an Annotation extension value.");
        if (annotation.AnnotationTime <= DateTime.FromFileTimeUtc(0) || annotation.AnnotationTime.Kind == DateTimeKind.Local)
            throw new UaException(UaStatusCodes.BadInvalidTimestamp, "An annotation requires a valid UTC creation timestamp.");
        return new UaHistoryAnnotation(annotation.AnnotationTime, record);
    }
}
