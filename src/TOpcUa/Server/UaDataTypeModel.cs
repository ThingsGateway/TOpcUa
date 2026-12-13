using System;
using System.Collections.Generic;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>把已编译或配置构造的完整描述器闭包直接安装到AddressSpace，不经过NodeSet/XML序列化或解析。</summary>
public static class UaDataTypeModel
{
    /// <summary>类型、定义及独立编码对象在同一模型事务发布，非法依赖、URI或身份碰撞保留原地址空间。</summary>
    public static UaModelChangeSet Install(UaAddressSpace space, IEnumerable<UaTypeDescriptor> descriptors, CancellationToken cancellationToken = default)
        => InstallCore(space, descriptors, false, cancellationToken);

    /// <summary>增量安装完整依赖闭包，已存在且定义相同的类型复用原节点；同身份不同定义明确失败。</summary>
    public static UaModelChangeSet EnsureInstalled(UaAddressSpace space, IEnumerable<UaTypeDescriptor> descriptors, CancellationToken cancellationToken = default)
        => InstallCore(space, descriptors, true, cancellationToken);

    /// <summary>先完成整批定义及已有节点校验，再通过单次事务发布缺少的类型和编码。</summary>
    /// <remarks>复用节点时比较真实类型定义、编码和反向归属，同一身份的不同模型明确拒绝。</remarks>
    private static UaModelChangeSet InstallCore(UaAddressSpace space, IEnumerable<UaTypeDescriptor> descriptors, bool reuseExisting, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(space); ArgumentNullException.ThrowIfNull(descriptors);
        var types = new List<UaTypeDescriptor>(); var namespaces = space.TextEncodingContext.NamespaceUris;
        foreach (var descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested(); ArgumentNullException.ThrowIfNull(descriptor);
            if (types.Count == UaComplexTypeModel.MaximumTypes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The data type installation exceeds its type budget.");
            if (descriptor.DataTypeId.NamespaceIndex == 0 || descriptor.DataTypeId.NamespaceIndex >= namespaces.Count
                || descriptor.NamespaceUri != namespaces[descriptor.DataTypeId.NamespaceIndex])
                throw new ArgumentException("A data type descriptor must belong to its registered namespace URI.", nameof(descriptors));
            if (descriptor.Kind == UaTypeKind.Enumeration && descriptor.EnumStorage != UaBuiltInType.Int32)
                throw new UaException(UaStatusCodes.BadNotSupported, "A non-Int32 enumeration requires its Binary dictionary model for online discovery.");
            types.Add(descriptor);
        }
        var registry = new UaComplexTypeRegistry(UaComplexTypeModel.MaximumTypes); registry.Register(types);
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        foreach (var descriptor in types)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parent = !descriptor.BaseDataTypeId.IsNull ? descriptor.BaseDataTypeId : descriptor.Kind switch
            {
                UaTypeKind.Enumeration => UaNodeIds.Enumeration,
                UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet => new UaNodeId((uint)descriptor.EnumStorage),
                UaTypeKind.Union => UaNodeIds.Union,
                UaTypeKind.OptionSet => UaNodeIds.OptionSet,
                _ => UaNodeIds.Structure
            };
            IUaEncodable? definition = null;
            if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.IntegerOptionSet or UaTypeKind.OptionSet)
            {
                var fields = new EnumField[descriptor.EnumMembers.Count];
                for (var index = 0; index < fields.Length; index++)
                {
                    var field = descriptor.EnumMembers[index];
                    fields[index] = new() { Name = field.Name, Value = field.Value, DisplayName = field.DisplayName, Description = field.Description };
                }
                definition = new EnumDefinition { Fields = fields };
            }
            else if (descriptor.Kind != UaTypeKind.ScalarAlias)
            {
                var fields = new StructureField[descriptor.Fields.Count];
                var subtyped = false;
                for (var index = 0; index < fields.Length; index++)
                {
                    var field = descriptor.Fields[index];
                    subtyped |= field.AllowSubtypes;
                    fields[index] = new()
                    {
                        Name = field.Name,
                        DataType = field.DataTypeId,
                        IsOptional = field.IsOptional || field.AllowSubtypes,
                        ValueRank = field.IsArray ? field.ArrayRank : UaValueRanks.Scalar
                    };
                }
                if (subtyped && descriptor.Kind == UaTypeKind.OptionalStructure)
                    throw new UaException(UaStatusCodes.BadNotSupported, "An optional structure cannot use the modern subtyped field definition.");
                definition = new StructureDefinition
                {
                    BaseDataType = parent,
                    DefaultEncodingId = descriptor.BinaryEncodingId,
                    StructureType = descriptor.Kind == UaTypeKind.Union ? subtyped ? StructureType.UnionWithSubtypedValues : StructureType.Union
                        : subtyped ? StructureType.StructureWithSubtypedValues
                        : descriptor.Kind == UaTypeKind.OptionalStructure ? StructureType.StructureWithOptionalFields : StructureType.Structure,
                    Fields = fields
                };
            }
            Add(new(descriptor.DataTypeId, NodeClass.DataType, new(descriptor.DataTypeId.NamespaceIndex, descriptor.Name), new(descriptor.Name),
                dataTypeDefinition: definition, options: new() { IsAbstract = descriptor.IsAbstract }), parent, UaNodeIds.HasSubtype);
            if (reuseExisting && space.TryGetNode(descriptor.DataTypeId, out _))
            {
                var encodings = space.Browse(new()
                {
                    NodeId = descriptor.DataTypeId,
                    ReferenceTypeId = UaNodeIds.HasEncoding,
                    BrowseDirection = BrowseDirection.Forward,
                    ResultMask = UaBrowseResultMasks.All
                });
                var expected = new HashSet<UaNodeId>();
                if (!descriptor.BinaryEncodingId.IsNull) expected.Add(descriptor.BinaryEncodingId);
                if (!descriptor.XmlEncodingId.IsNull) expected.Add(descriptor.XmlEncodingId);
                foreach (var encoding in encodings)
                    if (!expected.Remove(encoding.NodeId.NodeId)) throw Conflict();
                if (expected.Count != 0) throw Conflict();
            }
            foreach (var encoding in new[] { (descriptor.BinaryEncodingId, UaXmlNames.DefaultBinary), (descriptor.XmlEncodingId, UaXmlNames.DefaultXml) })
            {
                if (encoding.Item1.IsNull) continue;
                Add(new(encoding.Item1, NodeClass.Object, new(0, encoding.Item2), new(encoding.Item2), typeDefinition: UaNodeIds.DataTypeEncodingType),
                    descriptor.DataTypeId, UaNodeIds.HasEncoding);
            }
        }
        return space.ApplyUpdate(new(nodes, addedReferences: references), cancellationToken);

        void Add(UaNode node, UaNodeId parent, UaNodeId referenceType)
        {
            if (reuseExisting && space.TryGetNode(node.NodeId, out var existing))
            {
                if (existing!.NodeClass != node.NodeClass || existing.BrowseName != node.BrowseName
                    || existing.TypeDefinition != node.TypeDefinition
                    || !UaValueOperations.ContentEquals(existing.Read(UaAttributeIds.IsAbstract), node.Read(UaAttributeIds.IsAbstract))
                    || !UaValueOperations.ContentEquals(existing.Read(UaAttributeIds.DataTypeDefinition), node.Read(UaAttributeIds.DataTypeDefinition)))
                    throw Conflict();
                var parents = space.Browse(new()
                {
                    NodeId = node.NodeId,
                    ReferenceTypeId = referenceType,
                    BrowseDirection = BrowseDirection.Inverse,
                    ResultMask = UaBrowseResultMasks.All
                });
                if (parents.Length != 1 || parents[0].NodeId.NodeId != parent) throw Conflict();
                return;
            }
            nodes.Add(node);
            references.Add(new(parent, referenceType, node.NodeId));
        }
    }

    /// <summary>模型冲突保持类型不匹配语义，已有变量和类型定义继续有效。</summary>
    private static UaException Conflict() => new(UaStatusCodes.BadTypeMismatch, "The imported data type conflicts with an existing model definition.");
}
