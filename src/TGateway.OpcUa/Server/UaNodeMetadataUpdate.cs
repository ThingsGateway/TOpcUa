using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 服务端所有者对原节点的声明更新；未提供的字段保持原状，客户端属性写入权限不受影响。
/// 由外部读取回调实时供值的变量仅支持展示和访问位更新，其声明与正文应由该供值者维护。
/// 值类型请求在同步提交期间借用数组，地址空间在发布前取得数组独占副本。
/// </summary>
public readonly record struct UaNodeMetadataUpdate
{
    /// <summary>浏览路径的新限定名，命名空间必须已经在当前地址空间登记。</summary>
    public UaQualifiedName? BrowseName { get; init; }

    /// <summary>客户端读取和浏览时使用的新本地化显示名。</summary>
    public UaLocalizedText? DisplayName { get; init; }

    /// <summary>显式说明；空的本地化文本用于清空，null 保持原说明。</summary>
    public UaLocalizedText? Description { get; init; }

    /// <summary>变量或变量类型的新数据类型，和秩、维度、当前值共同校验。</summary>
    public UaNodeId? DataType { get; init; }

    /// <summary>变量声明的新秩，使用 <see cref="UaValueRanks"/> 中的标准常量。</summary>
    public int? ValueRank { get; init; }

    /// <summary>每维最大长度；空数组清除限制，null 保持原限制，提交时取得独占副本。</summary>
    public uint[]? ArrayDimensions { get; init; }

    /// <summary>变量新的总体访问位；服务端所有者仍可发布只读变量的当前值。</summary>
    public AccessLevelType? AccessLevel { get; init; }

    /// <summary>变量新的静态用户访问位，读取和写入继续与总体访问位求交。</summary>
    public AccessLevelType? UserAccessLevel { get; init; }

    /// <summary>对象或视图新的事件订阅和历史能力；null 保持原值，零值清除全部事件能力。</summary>
    public EventNotifierType? EventNotifier { get; init; }
}
