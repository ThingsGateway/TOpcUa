using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 普通挂载和临时文件共享标准模型构造，方法签名来自编译期生成表，发布仍由各自所有者负责。
/// </summary>
internal static class UaFileModel
{
    /// <summary>标准属性的具名身份、类型及缺省值，实例必须保持同一线合同。</summary>
    internal static IEnumerable<(UaNodeId Id, string Name, UaNodeId Type, UaVariant Value)> Properties()
    {
        yield return (UaNodeIds.FileTypeSize, "Size", UaNodeIds.UInt64, UaVariant.FromUInt64(0));
        yield return (UaNodeIds.FileTypeWritable, "Writable", UaNodeIds.Boolean, UaVariant.FromBoolean(false));
        yield return (UaNodeIds.FileTypeUserWritable, "UserWritable", UaNodeIds.Boolean, UaVariant.FromBoolean(false));
        yield return (UaNodeIds.FileTypeOpenCount, "OpenCount", UaNodeIds.UInt16, UaVariant.FromUInt16(0));
        yield return (UaNodeIds.FileTypeMimeType, "MimeType", UaNodeIds.String, new UaVariant(UaBuiltInType.String, null));
        yield return (UaNodeIds.FileTypeMaxByteStringLength, "MaxByteStringLength", UaNodeIds.UInt32, UaVariant.FromUInt32(0));
        yield return (UaNodeIds.FileTypeLastModifiedTime, "LastModifiedTime", UaNodeIds.DateTime, UaVariant.FromDateTime(DateTime.MinValue));
    }

    /// <summary>完整条目先在私有清单构造，所有子身份保留挂载既有的kind/path方案。</summary>
    internal static UaFileObject Create(UaFileSystemEntry entry, string identity, string name, string prefix, ushort namespaceIndex,
        int maximumBlockSize, UaNodeOptions? options, UaFileMethodHandler invoke, bool closeRemovesFile = false,
        UaNodeId rootType = default, UaQualifiedName? rootName = null)
    {
        var file = new UaFileObject(entry, identity, new UaNodeId(prefix + "o/" + entry.Path, namespaceIndex));
        file.Nodes.Add(new UaNode(file.Id, NodeClass.Object, rootName ?? new UaQualifiedName(namespaceIndex, name), new UaLocalizedText(name),
            typeDefinition: !rootType.IsNull ? rootType : entry.IsDirectory ? UaNodeIds.FileDirectoryType : UaNodeIds.FileType, options: options));
        var metadataOptions = ReadOnlyOptions(options);
        if (!entry.IsDirectory)
            foreach (var property in Properties())
            {
                var value = property.Name == "MaxByteStringLength" ? UaVariant.FromUInt32((uint)maximumBlockSize) : property.Value;
                var node = new UaNode(new UaNodeId(prefix + "p/" + entry.Path + "/" + property.Name, namespaceIndex), NodeClass.Variable,
                    new UaQualifiedName(0, property.Name), new UaLocalizedText(property.Name), property.Type, new UaDataValue(value),
                    typeDefinition: UaNodeIds.PropertyType, options: metadataOptions);
                file.Nodes.Add(node);
                file.Properties.Add(property.Name, node);
                file.References.Add(new(file.Id, UaNodeIds.HasProperty, node.NodeId));
            }
        file.Publish(entry);
        var ownerType = entry.IsDirectory ? UaNodeIds.FileDirectoryType : UaNodeIds.FileType;
        foreach (var descriptor in UaFileMethods.All)
            if (descriptor.TypeId == ownerType)
            {
                var standardMethod = descriptor.Id;
                var method = new UaMethod(descriptor.Inputs, descriptor.Outputs,
                    (context, cancellation) => invoke(file, standardMethod, context, cancellation))
                {
                    RemovesOwnNode = closeRemovesFile && standardMethod == UaNodeIds.FileTypeClose
                };
                AppendMethod(file.Nodes, file.References, file.Id,
                    new UaNodeId(prefix + "m/" + entry.Path + "/" + descriptor.Name, namespaceIndex),
                    new UaNodeId(prefix + "a/" + entry.Path + "/" + descriptor.Name + "/Input", namespaceIndex),
                    descriptor.OutputId.IsNull ? default : new UaNodeId(prefix + "a/" + entry.Path + "/" + descriptor.Name + "/Output", namespaceIndex),
                    descriptor.Name, method, metadataOptions);
            }
        return file;
    }

    /// <summary>方法及参数同属一个事务，类型声明与两类文件实例共用签名验证入口。</summary>
    internal static void AppendMethod(List<UaNode> nodes, List<UaModelReference> references, UaNodeId owner,
        UaNodeId id, UaNodeId inputId, UaNodeId outputId, string name, UaMethod method, UaNodeOptions? options)
    {
        nodes.Add(new UaNode(id, NodeClass.Method, new UaQualifiedName(0, name), new UaLocalizedText(name), method: method, options: options));
        references.Add(new(owner, UaNodeIds.HasComponent, id));
        nodes.Add(method.CreateArgumentsNode(inputId, true));
        references.Add(new(id, UaNodeIds.HasProperty, inputId));
        if (!outputId.IsNull)
        {
            nodes.Add(method.CreateArgumentsNode(outputId, false));
            references.Add(new(id, UaNodeIds.HasProperty, outputId));
        }
    }

    /// <summary>固定权限数组及DTO，宿主修改原配置不能改变后继动态文件的授权。</summary>
    internal static UaNodeOptions? CopyOptions(UaNodeOptions? options) => options is null ? null : options with
    {
        ArrayDimensions = options.ArrayDimensions?.AsSpan().ToArray(),
        RolePermissions = CopyPermissions(options.RolePermissions),
        UserRolePermissions = CopyPermissions(options.UserRolePermissions)
    };

    /// <summary>角色标识是值类型，独立复制可变权限声明即可隔离宿主所有权。</summary>
    private static RolePermissionType[]? CopyPermissions(RolePermissionType[]? values) => values is null ? null
        : Array.ConvertAll(values, static value => value == null ? null! : new RolePermissionType { RoleId = value.RoleId, Permissions = value.Permissions });

    /// <summary>内部元数据继承角色和安全限制，禁止通过线上Write重置为可写。</summary>
    internal static UaNodeOptions? ReadOnlyOptions(UaNodeOptions? options) => options is null ? null
        : options with { AccessLevel = AccessLevelType.CurrentRead, UserAccessLevel = AccessLevelType.CurrentRead, WriteMask = 0, UserWriteMask = 0 };
}

/// <summary>模型绑定只保留稳定文件及所有者，不保留单次请求或用户凭据。</summary>
internal delegate ValueTask<CallMethodResult> UaFileMethodHandler(UaFileObject file, UaNodeId method, UaMethodContext context, CancellationToken cancellationToken);
