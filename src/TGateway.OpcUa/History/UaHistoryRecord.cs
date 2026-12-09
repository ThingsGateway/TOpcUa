using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 存储内部的不可变编码快照，游标可以保留旧记录而不复制整个值图或暴露共享数组。
/// </summary>
internal sealed class UaHistoryRecord
{
    /// <summary>
    /// 来源时间用于有序索引，编码正文不向外部借出。
    /// </summary>
    internal DateTime Timestamp { get; }

    /// <summary>
    /// 品质索引用于查找可用插值边界，避免为跳过坏值而反复解码完整正文。
    /// </summary>
    internal uint StatusCode { get; }

    /// <summary>
    /// 归档值的独占 Binary 正文，由生成的 Variant 分派处理嵌套与数组。
    /// </summary>
    internal byte[] Body { get; }

    /// <summary>
    /// 同次提交的旧值共享只读审计事实，当前原始值不携带该对象。
    /// </summary>
    internal UaHistoryModification? Modification { get; }

    /// <summary>
    /// 响应快照的附加历史信息位，不写回原始归档正文或其它读者。
    /// </summary>
    private readonly uint _additionalStatus;

    /// <summary>
    /// 第一次接纳值时同步编码并取得所有权，非法嵌套或文本不能污染存储。
    /// </summary>
    internal UaHistoryRecord(UaDataValue value) : this(value, UaEncodingLimits.Default)
    {
    }

    /// <summary>外部快照按剩余字节预算编码，超长字段由统一编码器拒绝。</summary>
    internal UaHistoryRecord(UaDataValue value, UaEncodingLimits limits)
    {
        Timestamp = value.SourceTimestamp!.Value;
        StatusCode = value.StatusCode;
        var output = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(output, limits);
            writer.WriteDataValue(value);
            Body = output.Span.ToArray();
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(output);
        }
    }

    /// <summary>
    /// 修改记录复用已归档的不可变正文；作者和时间使用值快照，外部不能改变它。
    /// </summary>
    internal UaHistoryRecord(UaHistoryRecord value, UaHistoryModification modification)
    {
        Timestamp = value.Timestamp;
        StatusCode = value.StatusCode;
        Body = value.Body;
        Modification = modification;
    }

    /// <summary>
    /// 只为存在修改档案的原始值建立轻量元数据快照，仍共享不可变编码正文。
    /// </summary>
    internal UaHistoryRecord(UaHistoryRecord value, uint additionalStatus)
    {
        Timestamp = value.Timestamp;
        StatusCode = value.StatusCode;
        Body = value.Body;
        Modification = value.Modification;
        _additionalStatus = additionalStatus;
    }

    /// <summary>
    /// 每次交付重新解码得到独占的数组和扩展正文，消费者修改本页不会改变存储或后继页。
    /// </summary>
    internal UaDataValue Decode()
    {
        var reader = new UaBinaryReader(Body);
        var value = reader.ReadDataValue();
        return _additionalStatus == 0 ? value : value with { StatusCode = value.StatusCode | _additionalStatus };
    }
}
