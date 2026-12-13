using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>分页保存首次查询的字段值，普通完整结果仍直接移交已有协议数组。</summary>
internal readonly struct UaBrowseSnapshot
{
    /// <summary>每段最多512条，使本地及远程字段数组保持在大对象堆阈值以下。</summary>
    internal const int ReferencesPerBlock = 512;

    /// <summary>单页查询的独占结果，不再为相同内容建立紧凑副本。</summary>
    internal ReferenceDescription[]? Descriptions { get; }

    /// <summary>本地目标只保存需要输出的身份与字段，不持有可变节点实例。</summary>
    private readonly UaBrowseReference[][]? _local;

    /// <summary>最后一段允许不足容量，长度只按实际命中的本地引用计算。</summary>
    private readonly int _localCount;

    /// <summary>远程结果不含本地名称与类型定义，沿用已具备完整远程身份的值记录。</summary>
    private readonly UaRemoteReference[][]? _remote;

    /// <summary>两部分仍按先本地、后远程的原始顺序消费。</summary>
    internal int Length { get; }

    /// <summary>接收已经独占的完整协议结果，单页路径保持原有所有权。</summary>
    internal UaBrowseSnapshot(ReferenceDescription[] descriptions)
    {
        Descriptions = descriptions;
        _local = null;
        _localCount = 0;
        _remote = null;
        Length = descriptions.Length;
    }

    /// <summary>接收精确容量的首次字段快照，续点之间只共享不可变数组。</summary>
    internal UaBrowseSnapshot(UaBrowseReference[][] local, int localCount, UaRemoteReference[][]? remote, int remoteCount)
    {
        Descriptions = null;
        _local = local;
        _localCount = localCount;
        _remote = remote;
        Length = localCount + remoteCount;
    }

    /// <summary>授权只需当前目标身份，不为被拒绝的条目先建立协议对象。</summary>
    internal UaExpandedNodeId Target(int index) => Descriptions != null ? Descriptions[index].NodeId
        : index < _localCount ? new UaExpandedNodeId(Local(index).NodeId) : Remote(index - _localCount).TargetId;

    /// <summary>段下标由固定容量计算，避免遍历段目录或复制整条字段快照。</summary>
    private ref readonly UaBrowseReference Local(int index) => ref _local![index / ReferencesPerBlock][index % ReferencesPerBlock];

    /// <summary>远程身份也按同一分段上限寻址，不产生大型连续数组。</summary>
    private ref readonly UaRemoteReference Remote(int index) => ref _remote![index / ReferencesPerBlock][index % ReferencesPerBlock];

    /// <summary>只在目标获准进入当前页时投影首次字段，后续模型变更不改写输出。</summary>
    internal ReferenceDescription Description(int index)
    {
        if (Descriptions != null) return Descriptions[index];
        if (index < _localCount)
        {
            ref readonly var value = ref Local(index);
            return new ReferenceDescription
            {
                NodeId = new UaExpandedNodeId(value.NodeId),
                ReferenceTypeId = value.ReferenceTypeId,
                IsForward = value.IsForward,
                BrowseName = value.BrowseName,
                DisplayName = value.DisplayName,
                NodeClass = value.NodeClass,
                TypeDefinition = new UaExpandedNodeId(value.TypeDefinition)
            };
        }
        ref readonly var remote = ref Remote(index - _localCount);
        return new ReferenceDescription
        {
            NodeId = remote.TargetId,
            ReferenceTypeId = remote.ReferenceTypeId,
            IsForward = remote.IsForward,
            NodeClass = remote.NodeClass
        };
    }
}

/// <summary>本地浏览条目内联保存首次请求字段，字符串和不可变标识的内容继续共享。</summary>
internal readonly record struct UaBrowseReference(UaNodeId NodeId, UaNodeId ReferenceTypeId, UaNodeId TypeDefinition,
    UaQualifiedName BrowseName, UaLocalizedText DisplayName, NodeClass NodeClass, bool IsForward);
