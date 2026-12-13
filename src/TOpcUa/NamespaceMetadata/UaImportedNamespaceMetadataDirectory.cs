using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>借用外部NamespaceMetadata节点的有界索引，模型变化后重新解析，不保留已卸载对象的授权。</summary>
internal sealed class UaImportedNamespaceMetadataDirectory
{
    /// <summary>持续结构变更最多重读三次，不能让一次授权因无限重建占用线程。</summary>
    internal const int MaximumReadAttempts = 3;
    /// <summary>允许标准属性外的有界扩展属性，与客户端的属性浏览预算一致。</summary>
    private const int MaximumProperties = 64;
    /// <summary>模型事务和底层写入分别推进版本，二者共同标记完整图来源。</summary>
    private readonly long _version, _mutation;
    /// <summary>仅索引未归运行时目录所有的对象，按命名空间直接取得绑定。</summary>
    private readonly Dictionary<ushort, UaImportedNamespaceMetadata> _entries;

    /// <summary>构造后的结构索引不再修改，只有各绑定的权限正文快照可以独立换代。</summary>
    private UaImportedNamespaceMetadataDirectory(long version, long mutation, Dictionary<ushort, UaImportedNamespaceMetadata> entries)
    {
        _version = version; _mutation = mutation; _entries = entries;
    }

    /// <summary>结构校验不扫描图，普通节点值变化由绑定自身的内容比较识别。</summary>
    internal bool IsCurrent(UaAddressSpace space) => _version == space.ModelVersion && _mutation == space.ModelMutationStamp;

    /// <summary>授权只读取对应命名空间，缺省保持模型及宿主原有的默认值选择。</summary>
    internal UaNamespaceMetadataSnapshot? Read(UaAddressSpace space, ushort index)
        => _entries.TryGetValue(index, out var entry) ? entry.Read(space) : null;

    /// <summary>只在结构变化后浏览一次目录；URI和三个授权属性精确匹配标准名称，重复、坏形状和超量明确拒绝。</summary>
    internal static UaImportedNamespaceMetadataDirectory Create(UaServer server, Dictionary<ushort, UaNamespaceMetadataRegistration> managed)
    {
        var space = server.AddressSpace; var version = space.ModelVersion; var mutation = space.ModelMutationStamp;
        var namespaces = space.TextEncodingContext.NamespaceUris;
        var indices = new Dictionary<string, ushort>(namespaces.Count, StringComparer.Ordinal);
        for (var index = 0; index < namespaces.Count; index++) indices.Add(namespaces[index], (ushort)index);
        var roots = space.Browse(new()
        {
            NodeId = UaNodeIds.ServerNamespaces,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward,
            IncludeSubtypes = true,
            NodeClassMask = (uint)NodeClass.Object,
            ResultMask = UaBrowseResultMasks.All
        });
        if (server.MaximumNamespaceMetadata is < 1 or > 65536 || roots.Length > server.MaximumNamespaceMetadata)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The imported namespace metadata directory exceeds its limit.");
        var entries = new Dictionary<ushort, UaImportedNamespaceMetadata>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in roots)
        {
            if (!space.IsSubtypeOf(reference.TypeDefinition.NodeId, UaNodeIds.NamespaceMetadataType)) continue;
            if (!space.TryGetNode(reference.NodeId.NodeId, out var root)) throw Invalid();
            var properties = space.Browse(new()
            {
                NodeId = root!.NodeId,
                ReferenceTypeId = UaNodeIds.HasProperty,
                IncludeSubtypes = true,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            });
            if (properties.Length > MaximumProperties) throw Invalid();
            UaNode? uri = null, roles = null, users = null, restrictions = null;
            foreach (var field in properties)
            {
                if (field.BrowseName.NamespaceIndex != 0) continue;
                var name = field.BrowseName.Name;
                if (name is not ("NamespaceUri" or "DefaultRolePermissions" or "DefaultUserRolePermissions" or "DefaultAccessRestrictions")) continue;
                if (!space.TryGetNode(field.NodeId.NodeId, out var node) || node!.NodeClass != NodeClass.Variable) throw Invalid();
                var type = name == "NamespaceUri" ? UaNodeIds.String : name == "DefaultAccessRestrictions" ? UaNodeIds.AccessRestrictionType : UaNodeIds.RolePermissionType;
                var rank = name is "NamespaceUri" or "DefaultAccessRestrictions" ? UaValueRanks.Scalar : UaValueRanks.OneDimension;
                if (!space.IsSubtypeOf(node.DataType, type) || node.ValueRank != rank) throw Invalid();
                if (name == "NamespaceUri") Assign(ref uri, node);
                else if (name == "DefaultRolePermissions") Assign(ref roles, node);
                else if (name == "DefaultUserRolePermissions") Assign(ref users, node);
                else Assign(ref restrictions, node);
            }
            if (uri == null) throw Invalid();
            var actual = UaNamespaceMetadataClient.Scalar<string>(UaImportedNamespaceMetadata.Value(space, uri), UaBuiltInType.String);
            if (!seen.Add(actual)) throw Invalid();
            if (!indices.TryGetValue(actual, out var index)) throw Invalid();
            if (managed.TryGetValue(index, out var registration) && ReferenceEquals(root, registration.Root)) continue;
            entries.Add(index, new(root, uri, actual, roles, users, restrictions));
        }
        return new(version, mutation, entries);
    }

    /// <summary>同名标准属性不能任意取首项，否则攻击者可利用浏览顺序改变授权结果。</summary>
    private static void Assign(ref UaNode? destination, UaNode node)
    {
        if (destination != null) throw Invalid();
        destination = node;
    }

    /// <summary>无效导入模型不能降级为不受限制的缺省权限。</summary>
    private static UaException Invalid() => new(UaStatusCodes.BadUserAccessDenied, "The imported namespace metadata is ambiguous or invalid.");
}
