using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>真实地址空间上的类型化告警组，动态成员以标准引用为准，模型不变时复用浏览快照。</summary>
public sealed class UaAlarmGroup
{
    /// <summary>单组的类型化写入预算，不为成员无限增长建立无界索引。</summary>
    public const int MaximumMembers = 4096;
    /// <summary>所有目录操作沿所属条件锁串行，节点事务在模型锁内复核所有权。</summary>
    internal UaConditionManager Manager { get; }
    /// <summary>保存实际节点对象，删除重建相同编号不能复活旧包装器。</summary>
    internal UaNode Node { get; }
    /// <summary>模型目录变更时才重新浏览，普通值更新不重复分配成员目录。</summary>
    private long _memberVersion = -1;
    /// <summary>直接引用增删也使快照失效，不仅依赖整批模型提交。</summary>
    private long _memberMutation = -1;
    /// <summary>内部只读借用浏览结果，对外仅交付独占身份数组。</summary>
    private ReferenceDescription[] _members = Array.Empty<ReferenceDescription>();

    /// <summary>包装器只能由已经核对类型和实例归属的条件目录构造。</summary>
    internal UaAlarmGroup(UaConditionManager manager, UaNode node)
    {
        Manager = manager;
        Node = node;
    }

    /// <summary>组在当前服务器中的实际身份。</summary>
    public UaNodeId NodeId => Node.NodeId;

    /// <summary>添加本目录实际拥有的告警，不允许跨服务器的同编号对象冒充成员。</summary>
    public bool AddMember(UaCondition alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (Manager.Gate)
        {
            Manager.Require(alarm);
            return AddMemberCore(alarm.Node);
        }
    }

    /// <summary>普通组只接受告警；抑制组还允许Boolean标量来源变量。重复成员不产生重复引用。</summary>
    public bool AddMember(UaNodeId memberId)
    {
        lock (Manager.Gate)
        {
            Require();
            if (!Manager.Server.AddressSpace.TryGetNode(memberId, out var member))
                throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm group member does not exist.");
            return AddMemberCore(member!);
        }
    }

    /// <summary>移除当前标准成员关系，其他组与条件实例仍保持原状态。</summary>
    public bool RemoveMember(UaNodeId memberId)
    {
        lock (Manager.Gate)
        {
            var references = ReadMembers();
            var removed = new List<UaModelReference>();
            foreach (var reference in references)
                if (reference.NodeId.ServerIndex == 0 && reference.NodeId.NamespaceUri == null && reference.NodeId.NodeId == memberId)
                    removed.Add(new(NodeId, reference.ReferenceTypeId, memberId));
            if (removed.Count == 0) return false;
            if (!Manager.Server.AddressSpace.TryGetNode(memberId, out var member)) return false;
            Manager.Server.AddressSpace.ApplyOwnedReferences(Node, member!, new UaAddressSpaceUpdate(removedReferences: removed));
            return true;
        }
    }

    /// <summary>成员结果独占复制并按NodeId去重，修改返回数组不会改变后续查询。</summary>
    public UaNodeId[] GetMemberIds()
    {
        lock (Manager.Gate)
        {
            var result = new HashSet<UaNodeId>();
            foreach (var member in ReadMembers())
                if (member.NodeId.ServerIndex == 0 && member.NodeId.NamespaceUri == null) result.Add(member.NodeId.NodeId);
            var ids = new UaNodeId[result.Count];
            result.CopyTo(ids);
            return ids;
        }
    }

    /// <summary>仅移除组自身和其关系，成员告警及其他组不属于本包装器的删除范围。</summary>
    public void Remove()
    {
        lock (Manager.Gate)
        {
            Require();
            Manager.Server.AddressSpace.RemoveOwnedNodes(new[] { Node });
            _members = Array.Empty<ReferenceDescription>();
        }
    }

    /// <summary>在地址空间版本稳定时捕获成员，外部连续变更时明确拒绝，不能缓存拼接出的混合目录。</summary>
    private ReferenceDescription[] ReadMembers()
    {
        Require();
        var space = Manager.Server.AddressSpace;
        if (_memberVersion == space.ModelVersion && _memberMutation == space.ModelMutationStamp) return _members;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var version = space.ModelVersion;
            var mutation = space.ModelMutationStamp;
            var members = space.Browse(new BrowseDescription
            {
                NodeId = NodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.AlarmGroupMember,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            });
            Require();
            if (version != space.ModelVersion || mutation != space.ModelMutationStamp) continue;
            if (members.Length > MaximumMembers) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm group member capacity has been exceeded.");
            _members = members;
            _memberVersion = version;
            _memberMutation = mutation;
            return members;
        }
        throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm group changed during member capture.");
    }

    /// <summary>抑制评估只控制本目录注册的真实告警，布尔来源和外部对象不会被当作可写条件。</summary>
    internal void CollectAlarms(HashSet<UaCondition> result, UaCondition? except = null)
    {
        foreach (var member in ReadMembers())
            if (member.NodeId.ServerIndex == 0 && member.NodeId.NamespaceUri == null
                && Manager.TryGet(member.NodeId.NodeId, out var alarm) && !ReferenceEquals(alarm, except)) result.Add(alarm!);
    }

    /// <summary>只有仍属原模型的组才可读写，旧包装器不会绑定替代节点。</summary>
    internal void Require()
    {
        Manager.RequireActive();
        if (Node.IsDeleted || !Manager.Server.AddressSpace.TryGetNode(NodeId, out var current) || !ReferenceEquals(Node, current))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The alarm group has been removed or replaced.");
    }

    /// <summary>验证完整成员合同及预算后一次提交，失败不发布半条正反向关系。</summary>
    private bool AddMemberCore(UaNode member)
    {
        var references = ReadMembers();
        var space = Manager.Server.AddressSpace;
        var suppression = space.IsSubtypeOf(Node.TypeDefinition, UaNodeIds.AlarmSuppressionGroupType);
        if (!(member.NodeClass == NodeClass.Object && space.IsSubtypeOf(member.TypeDefinition, UaNodeIds.AlarmConditionType))
            && !(suppression && member.NodeClass == NodeClass.Variable && member.ValueRank == UaValueRanks.Scalar
                && space.IsSubtypeOf(member.DataType, UaNodeIds.Boolean)))
            throw new UaException(UaStatusCodes.BadTypeDefinitionInvalid, "The node is not a valid member for this alarm group.");
        foreach (var reference in references)
            if (reference.NodeId.ServerIndex == 0 && reference.NodeId.NamespaceUri == null && reference.NodeId.NodeId == member.NodeId) return false;
        if (references.Length >= MaximumMembers) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm group member capacity has been reached.");
        var relation = new UaModelReference(NodeId, suppression ? UaNodeIds.AlarmSuppressionGroupMember : UaNodeIds.AlarmGroupMember, member.NodeId);
        space.ApplyOwnedReferences(Node, member, new UaAddressSpaceUpdate(addedReferences: new[] { relation }));
        return true;
    }
}
