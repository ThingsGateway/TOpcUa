using System;
using System.Threading;

namespace TOpcUa;

/// <summary>外部对象的默认权限按实际值生效，只在正文变化时深复制和编译，未变化的授权不创建配置对象。</summary>
internal sealed class UaImportedNamespaceMetadata
{
    /// <summary>权限数组及节点标识具有命名空间元数据预算，不允许单次授权复制任意大正文。</summary>
    private static readonly UaEncodingLimits Limits = new(maxByteStringLength: UaNamespaceMetadataSnapshot.MaximumTextLength * sizeof(int),
        maxArrayLength: UaRolePermissions.MaximumRoles);
    /// <summary>对象、URI及授权字段均保留原实例，外部替换后不能继续使用旧值。</summary>
    private readonly UaNode _root, _uri;
    /// <summary>不存在的可选属性保持缺省，不把缺失安全位误当成显式零。</summary>
    private readonly UaNode? _roles, _users, _restrictions;
    /// <summary>绑定时的稳定URI，运行时改变身份必须重新同步目录。</summary>
    private readonly string _namespaceUri;
    /// <summary>正文及编译表一起发布，比较基线拥有独立数组，能够发现宿主原地修改。</summary>
    private UaImportedNamespaceDefaults? _defaults;

    /// <summary>结构绑定只借用节点，不注册清理动作或接管导入模型的生命周期。</summary>
    internal UaImportedNamespaceMetadata(UaNode root, UaNode uri, string namespaceUri, UaNode? roles, UaNode? users, UaNode? restrictions)
    {
        _root = root; _uri = uri; _namespaceUri = namespaceUri; _roles = roles; _users = users; _restrictions = restrictions;
    }

    /// <summary>每次采用当前字段值；失败不回退到曾经许可的快照，恢复合法正文后原上下文立即可用。</summary>
    internal UaNamespaceMetadataSnapshot Read(UaAddressSpace space)
    {
        if (!space.TryGetNode(_root.NodeId, out var root) || !ReferenceEquals(root, _root)
            || !string.Equals(UaNamespaceMetadataClient.Scalar<string>(Value(space, _uri), UaBuiltInType.String), _namespaceUri, StringComparison.Ordinal))
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The imported namespace metadata identity changed.");
        var roles = _roles == null ? (UaVariant?)null : Value(space, _roles);
        var users = _users == null ? (UaVariant?)null : Value(space, _users);
        var restrictions = _restrictions == null ? (UaVariant?)null : Value(space, _restrictions);
        var previous = Volatile.Read(ref _defaults);
        if (previous != null && Same(previous.Roles, roles) && Same(previous.Users, users) && Same(previous.Restrictions, restrictions)) return previous.Snapshot;
        roles = Copy(roles); users = Copy(users); restrictions = Copy(restrictions);
        var snapshot = new UaNamespaceMetadataSnapshot(new()
        {
            NamespaceUri = _namespaceUri,
            DefaultRolePermissions = roles is { } declared ? UaNamespaceMetadataClient.Roles(declared) : null,
            DefaultUserRolePermissions = users is { } user ? UaNamespaceMetadataClient.Roles(user) : null,
            DefaultAccessRestrictions = restrictions is { } access ? (Protocol.AccessRestrictionType)UaNamespaceMetadataClient.Scalar<ushort>(access, UaBuiltInType.UInt16) : null
        });
        Volatile.Write(ref _defaults, new(roles, users, restrictions, snapshot));
        return snapshot;
    }

    /// <summary>字段读值先核对原实例及Good状态，拒绝缺失、退役、错误和空DataValue。</summary>
    internal static UaVariant Value(UaAddressSpace space, UaNode node)
    {
        if (!space.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(current, node))
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "An imported namespace metadata field was removed or replaced.");
        var result = node.Read(UaAttributeIds.Value);
        if (result.StatusCode != UaStatusCodes.Good || result.Value is not { } value)
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "An imported namespace metadata field is not readable.");
        return value;
    }

    /// <summary>存在性与内容共同决定是否重新编译，null数组仍保持标准空表语义。</summary>
    private static bool Same(UaVariant? left, UaVariant? right)
        => left.HasValue == right.HasValue && (left is not { } value || UaValueOperations.ContentEquals(value, right!.Value, Limits));

    /// <summary>只在值变化时建立比较基线，不借用宿主可继续修改的扩展正文。</summary>
    private static UaVariant? Copy(UaVariant? value) => value is { } actual ? UaValueOperations.Clone(actual, Limits) : null;
}

/// <summary>一个完整权限代次同时保存独占原值和不可变编译结果，读取者不会组合不同代次。</summary>
internal sealed record UaImportedNamespaceDefaults(UaVariant? Roles, UaVariant? Users, UaVariant? Restrictions, UaNamespaceMetadataSnapshot Snapshot);
