using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 已发送通知保留原节点实例及所用权限，重传时重新授权，删除重建同编号节点不能承接旧正文。
/// </summary>
internal readonly record struct UaNotificationAccess(UaNode Node, PermissionType Permission, EventNotifierType Events = default,
    bool Retired = false, bool CompletedRemoval = false)
{
    /// <summary>原节点的动态授权与静态访问位必须同时保留，未配置角色授权也不能跳过静态撤权或删除检查。</summary>
    internal uint Check(UaAuthorizationContext? authorization)
    {
        if (Retired) return UaStatusCodes.BadNodeIdUnknown;
        var completed = CompletedRemoval && Permission == PermissionType.ReceiveEvents && Node.NodeClass == NodeClass.Object && Events == default;
        var status = authorization?.Check(Node, Permission, completed) ?? UaStatusCodes.Good;
        if (status != UaStatusCodes.Good) return status;
        if (completed) return UaStatusCodes.Good;
        status = Node.CheckReadAccess(Permission);
        return status == UaStatusCodes.Good && (Node.EventNotifier & Events) != Events ? UaStatusCodes.BadNotSupported : status;
    }

    /// <summary>完成删除的清除通知保存原对象授权快照，重启后不得借用同编号替代节点的宽权限。</summary>
    internal void WriteCheckpoint(ref UaBinaryWriter writer)
    {
        writer.WriteNodeId(Node.NodeId);
        writer.WriteUInt32((uint)Permission);
        writer.WriteByte((byte)Events);
        writer.WriteBoolean(Retired || Node.IsDeleted && !CompletedRemoval);
        writer.WriteBoolean(CompletedRemoval);
        if (!CompletedRemoval) return;
        writer.WriteNodeId(Node.TypeDefinition);
        writer.WriteBoolean(Node.ConditionFilteredRetain);
        writer.WriteUInt32(Node.AccessRestrictions is { } restrictions ? (uint)restrictions : uint.MaxValue);
        WritePermissions(ref writer, Node.RolePermissions);
        WritePermissions(ref writer, Node.UserRolePermissions);
    }

    /// <summary>普通依赖仍要求当前模型；独立标记的条件或程序完成删除事件恢复原权限对象并继续动态撤权。</summary>
    internal static UaNotificationAccess ReadCheckpoint(ref UaBinaryReader reader, UaAddressSpace space)
    {
        var id = reader.ReadNodeId();
        var permission = (PermissionType)reader.ReadUInt32();
        var events = (EventNotifierType)reader.ReadByte();
        var retired = reader.ReadBoolean();
        var completed = reader.ReadBoolean();
        if (id.IsNull || permission == 0 || (permission & ~(PermissionType.Read | PermissionType.ReadHistory | PermissionType.Browse
            | PermissionType.ReadRolePermissions | PermissionType.ReceiveEvents)) != 0 || (events & ~EventNotifierType.SubscribeToEvents) != 0)
            throw UaSubscriptionSnapshot.Invalid();
        UaNode? node;
        if (completed)
        {
            if (permission != PermissionType.ReceiveEvents || events != default || id.NamespaceIndex == 0) throw UaSubscriptionSnapshot.Invalid();
            var type = reader.ReadNodeId();
            if (!space.IsSubtypeOf(type, UaNodeIds.ConditionType) && !space.IsSubtypeOf(type, UaNodeIds.ProgramStateMachineType)) throw UaSubscriptionSnapshot.Invalid();
            var filteredRetain = reader.ReadBoolean();
            var restrictions = reader.ReadUInt32();
            const AccessRestrictionType allowed = AccessRestrictionType.SigningRequired | AccessRestrictionType.EncryptionRequired
                | AccessRestrictionType.SessionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
            if (restrictions != uint.MaxValue && (restrictions & ~(uint)allowed) != 0) throw UaSubscriptionSnapshot.Invalid();
            node = new UaNode(id, NodeClass.Object, new UaQualifiedName(id.NamespaceIndex, "RemovedEventInstance"), default, typeDefinition: type,
                options: new UaNodeOptions
                {
                    ConditionFilteredRetain = filteredRetain,
                    AccessRestrictions = restrictions == uint.MaxValue ? null : (AccessRestrictionType)restrictions,
                    RolePermissions = ReadPermissions(ref reader),
                    UserRolePermissions = ReadPermissions(ref reader)
                });
            node.MarkDeleted();
        }
        else if (!space.TryGetNode(id, out node)) throw UaSubscriptionSnapshot.Invalid();
        return new UaNotificationAccess(node!, permission, events, retired, completed);
    }

    /// <summary>检查点仅在保存时复制已编译角色表，实时发送不创建协议权限数组。</summary>
    private static void WritePermissions(ref UaBinaryWriter writer, UaRolePermissions? table)
    {
        writer.WriteBoolean(table != null);
        if (table == null) return;
        var values = table.Encode();
        writer.WriteInt32(values.Length);
        foreach (var value in values) writer.WriteExtensionObject(value);
    }

    /// <summary>表长在分配前受固定角色预算限制，恢复不接受任意扩展对象冒充权限。</summary>
    private static RolePermissionType[]? ReadPermissions(ref UaBinaryReader reader)
    {
        if (!reader.ReadBoolean()) return null;
        var values = new RolePermissionType[UaSubscriptionSnapshot.ReadCount(ref reader, UaRolePermissions.MaximumRoles)];
        for (var index = 0; index < values.Length; index++)
            values[index] = UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject()) as RolePermissionType ?? throw UaSubscriptionSnapshot.Invalid();
        return values;
    }
}
