using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>客户端收到的独占条件快照，条件与分支共同标识缓存项，缺失可选状态不会被误报为false。</summary>
public sealed class UaConditionEvent
{
    /// <summary>事件的具体标准或业务派生类型。</summary>
    public UaNodeId EventType { get; }
    /// <summary>原EventId的独占正文，可直接交给确认、复核和注释方法。</summary>
    public ReadOnlyMemory<byte> EventId { get; }
    /// <summary>服务端条件实例的NodeId，来自ConditionType空浏览路径的NodeId属性。</summary>
    public UaNodeId ConditionId { get; }
    /// <summary>空身份表示当前分支，非空身份只属于该历史代次。</summary>
    public UaNodeId BranchId { get; }
    /// <summary>为false时客户端应从活动条件目录移除此分支。</summary>
    public bool Retain { get; }
    /// <summary>原事件报告时的条件启用状态。</summary>
    public bool Enabled { get; }
    /// <summary>可确认条件才具有该状态，其他条件保留null。</summary>
    public bool? Acked { get; }
    /// <summary>服务端未实现可选复核状态时保留null。</summary>
    public bool? Confirmed { get; }
    /// <summary>只有告警具有激活状态，普通条件和对话不伪造激活位。</summary>
    public bool? Active { get; }
    /// <summary>原事件标准严重程度，范围为1至1000。</summary>
    public ushort Severity { get; }
    /// <summary>原始本地化消息，不以显示文本推断身份或状态。</summary>
    public UaLocalizedText Message { get; }
    /// <summary>事件实际发生的UTC时刻。</summary>
    public DateTime Time { get; }
    /// <summary>服务端接收此事件的UTC时刻。</summary>
    public DateTime ReceiveTime { get; }
    /// <summary>真实事件来源，与条件实例身份分别保存。</summary>
    public UaNodeId SourceNode { get; }
    /// <summary>条件品质的原标准状态码。</summary>
    public uint Quality { get; }
    /// <summary>该分支在报告时已保存的本地化注释。</summary>
    public UaLocalizedText Comment { get; }

    /// <summary>解码保留完整生成布局的条件通知并取得独占EventId；刷新和溢出标记由条件缓存单独处理。</summary>
    public static UaConditionEvent Decode(EventFieldList notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.EventFields is not { Length: UaConditionEventLayout.Count } fields) throw Invalid();
        try { return new UaConditionEvent(fields); }
        catch (Exception exception) when (exception is InvalidCastException or NullReferenceException or ArgumentException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "A condition field has an invalid scalar value.", exception);
        }
    }

    /// <summary>固定选择布局完整验证后才创建快照，调用方后续修改原事件数组或EventId不会污染缓存。</summary>
    internal UaConditionEvent(UaVariant[] fields)
    {
        EventType = Node(fields, UaConditionEventLayout.EventType);
        var id = Scalar(fields, UaConditionEventLayout.EventId, UaBuiltInType.ByteString).Value as byte[];
        if (id is not { Length: > 0 and <= 4096 }) throw Invalid();
        EventId = id.AsSpan().ToArray();
        ConditionId = Node(fields, UaConditionEventLayout.ConditionId);
        BranchId = Node(fields, UaConditionEventLayout.BranchId);
        SourceNode = Node(fields, UaConditionEventLayout.SourceNode);
        if (EventType.IsNull || ConditionId.IsNull || SourceNode.IsNull) throw Invalid();
        Retain = Scalar(fields, UaConditionEventLayout.Retain, UaBuiltInType.Boolean).GetBoolean();
        Enabled = Scalar(fields, UaConditionEventLayout.Enabled, UaBuiltInType.Boolean).GetBoolean();
        Acked = OptionalBoolean(fields, UaConditionEventLayout.Acked);
        Confirmed = OptionalBoolean(fields, UaConditionEventLayout.Confirmed);
        Active = OptionalBoolean(fields, UaConditionEventLayout.Active);
        Severity = Scalar(fields, UaConditionEventLayout.Severity, UaBuiltInType.UInt16).GetUInt16();
        if (Severity is < UaEvent.MinimumSeverity or > UaEvent.MaximumSeverity) throw Invalid();
        Message = Text(fields, UaConditionEventLayout.Message);
        Comment = Text(fields, UaConditionEventLayout.Comment);
        Time = Scalar(fields, UaConditionEventLayout.Time, UaBuiltInType.DateTime).GetDateTime();
        ReceiveTime = Scalar(fields, UaConditionEventLayout.ReceiveTime, UaBuiltInType.DateTime).GetDateTime();
        Quality = Scalar(fields, UaConditionEventLayout.Quality, UaBuiltInType.StatusCode).GetStatusCode();
    }

    /// <summary>每个字段必须保持标准标量标签，显式矩阵尺寸不能混入标量成功结果。</summary>
    internal static UaVariant Scalar(UaVariant[] fields, int index, UaBuiltInType type)
    {
        var value = fields[index];
        if (value.Type != type || value.IsArray || value.Dimensions != null) throw Invalid();
        return value;
    }

    /// <summary>节点身份必须保留实际NodeId值，字符串外观不能代替标准类型。</summary>
    private static UaNodeId Node(UaVariant[] fields, int index)
        => Scalar(fields, index, UaBuiltInType.NodeId).Value is UaNodeId id ? id : throw Invalid();

    /// <summary>缺失可选布尔仅允许真正的空标量，错误标签不被降格为null。</summary>
    private static bool? OptionalBoolean(UaVariant[] fields, int index)
    {
        var value = fields[index];
        return value.Type == UaBuiltInType.Null && !value.IsArray && value.Dimensions == null && value.Value == null
            ? null : Scalar(fields, index, UaBuiltInType.Boolean).GetBoolean();
    }

    /// <summary>消息和注释的文本与语言均有固定预算，避免远端字段放大长期缓存。</summary>
    private static UaLocalizedText Text(UaVariant[] fields, int index)
    {
        if (Scalar(fields, index, UaBuiltInType.LocalizedText).Value is not UaLocalizedText text
            || text.Text?.Length > 16384 || text.Locale?.Length > 64) throw Invalid();
        return text;
    }

    /// <summary>坏通知以协议解码错误失败，不把字段缺失解释为清除条件。</summary>
    private static UaException Invalid() => new(UaStatusCodes.BadDecodingError, "The condition notification does not match the generated event layout.");
}
