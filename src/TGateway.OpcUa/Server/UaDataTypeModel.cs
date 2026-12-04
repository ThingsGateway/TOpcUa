using System;
using System.Collections.Generic;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>把已编译或配置构造的完整描述器闭包直接安装到AddressSpace，不经过NodeSet/XML序列化或解析。</summary>
public static class UaDataTypeModel
{
    /// <summary>类型、定义及独立编码对象在同一模型事务发布，非法依赖、URI或身份碰撞保留原地址空间。</summary>
    public static UaModelChangeSet Install(UaAddressSpace space, IEnumerable<UaTypeDescriptor> descriptors, CancellationToken cancellationToken = default)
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
                UaTypeKind.Union => UaNodeIds.Union, UaTypeKind.OptionSet => UaNodeIds.OptionSet, _ => UaNodeIds.Structure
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
                    fields[index] = new() { Name = field.Name, DataType = field.DataTypeId, IsOptional = field.IsOptional || field.AllowSubtypes,
                        ValueRank = field.IsArray ? field.ArrayRank : UaValueRanks.Scalar };
                }
                if (subtyped && descriptor.Kind == UaTypeKind.OptionalStructure)
                    throw new UaException(UaStatusCodes.BadNotSupported, "An optional structure cannot use the modern subtyped field definition.");
                definition = new StructureDefinition { BaseDataType = parent, DefaultEncodingId = descriptor.BinaryEncodingId,
                    StructureType = descriptor.Kind == UaTypeKind.Union ? subtyped ? StructureType.UnionWithSubtypedValues : StructureType.Union
                        : subtyped ? StructureType.StructureWithSubtypedValues
                        : descriptor.Kind == UaTypeKind.OptionalStructure ? StructureType.StructureWithOptionalFields : StructureType.Structure,
                    Fields = fields };
            }
            nodes.Add(new(descriptor.DataTypeId, NodeClass.DataType, new(descriptor.DataTypeId.NamespaceIndex, descriptor.Name), new(descriptor.Name),
                dataTypeDefinition: definition, options: new() { IsAbstract = descriptor.IsAbstract }));
            references.Add(new(parent, UaNodeIds.HasSubtype, descriptor.DataTypeId));
            foreach (var encoding in new[] { (descriptor.BinaryEncodingId, UaXmlNames.DefaultBinary), (descriptor.XmlEncodingId, UaXmlNames.DefaultXml) })
            {
                if (encoding.Item1.IsNull) continue;
                nodes.Add(new(encoding.Item1, NodeClass.Object, new(0, encoding.Item2), new(encoding.Item2), typeDefinition: UaNodeIds.DataTypeEncodingType));
                references.Add(new(descriptor.DataTypeId, UaNodeIds.HasEncoding, encoding.Item1));
            }
        }
        return space.ApplyUpdate(new(nodes, addedReferences: references), cancellationToken);
    }
}
