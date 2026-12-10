using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace TGateway.OpcUa.Generators;

/// <summary>一个 Roslyn 输出槽的模型、字段引用和声明。链接失败时只保留整批的诊断文字。</summary>
internal readonly struct UaModelEmission(UaModelInput input, UaLinkedModel model, UaTypedModelIndex? index,
    ImmutableArray<INamedTypeSymbol> declarations, bool usesAllEncodings, string? error)
{
    /// <summary>源模型正文及 CLR 目标名共同识别本文件的输入变化。</summary>
    internal readonly UaModelInput Input = input;
    /// <summary>完整链接后的本地字段和 URI，含从其他模型继承的内容。</summary>
    internal readonly UaLinkedModel Model = model;
    /// <summary>字段映射与父链所需的类型索引；直接子类型验证还需当前批次的全部编码。</summary>
    internal readonly UaTypedModelIndex? Index = index;
    /// <summary>含显式 C# 声明时按当前编译符号重新生成成员绑定。</summary>
    internal readonly ImmutableArray<INamedTypeSymbol> Declarations = declarations;
    /// <summary>输出是否嵌入全批已知编码及派生关系。</summary>
    internal readonly bool UsesAllEncodings = usesAllEncodings;
    /// <summary>链接阶段的首个诊断，阻止同批所有源码发布。</summary>
    internal readonly string? Error = error;
}

/// <summary>按实际生成输入复用同一驱动内的输出，成员顺序、跨文件继承和引用身份参与比较。</summary>
internal sealed class UaModelEmissionComparer : IEqualityComparer<UaModelEmission>
{
    /// <summary>比较器不持有模型、驱动或输出，全部输入由 Roslyn 管理退场。</summary>
    internal static readonly UaModelEmissionComparer Instance = new();

    /// <summary>只复用完整本地声明和关联类型语义均相同的输出，涉及全编码表或 C# 语义时随批次更新。</summary>
    public bool Equals(UaModelEmission x, UaModelEmission y)
    {
        if (x.Error != null || y.Error != null) return x.Error == y.Error;
        if (ReferenceEquals(x.Index, y.Index) && ReferenceEquals(x.Model.Types, y.Model.Types))
            return true;
        if (x.UsesAllEncodings || y.UsesAllEncodings || !x.Declarations.IsEmpty || !y.Declarations.IsEmpty
            || x.Input.Name != y.Input.Name || x.Input.Namespace != y.Input.Namespace || x.Input.Text != y.Input.Text
            || !x.Model.NamespaceUris.SequenceEqual(y.Model.NamespaceUris, StringComparer.Ordinal)
            || x.Model.Types.Count != y.Model.Types.Count)
            return false;
        using var right = y.Model.Types.Values.GetEnumerator();
        foreach (var left in x.Model.Types.Values)
        {
            if (!right.MoveNext() || !SameType(left, right.Current)) return false;
        }
        var first = x.Index!;
        var second = y.Index!;
        if (first.Types.Count != second.Types.Count || !first.SubtypedTypes.SetEquals(second.SubtypedTypes))
            return false;
        foreach (var item in first.Types)
        {
            var type = item.Value;
            if (!second.Types.TryGetValue(item.Key, out var other)
                || first.Owners[item.Key] != second.Owners[item.Key] || type.Name != other.Name
                || type.Kind != other.Kind || type.Storage != other.Storage || type.BaseDataTypeId?.Key != other.BaseDataTypeId?.Key)
                return false;
        }
        return true;
    }

    /// <summary>本地完整描述器计入每个编码身份、顺序字段、枚举元数据、XML 命名空间和继承前缀。</summary>
    private static bool SameType(UaModelType left, UaModelType right)
    {
        if (left.DataTypeId.Key != right.DataTypeId.Key || left.EncodingId?.Key != right.EncodingId?.Key
            || left.XmlEncodingId?.Key != right.XmlEncodingId?.Key || left.BaseDataTypeId?.Key != right.BaseDataTypeId?.Key
            || left.XmlNamespaceUri != right.XmlNamespaceUri || left.IsAbstract != right.IsAbstract
            || left.InheritedFieldCount != right.InheritedFieldCount || left.Kind != right.Kind
            || left.Storage != right.Storage || left.Name != right.Name || left.Fields.Count != right.Fields.Count
            || !left.Members.SequenceEqual(right.Members))
            return false;
        for (var i = 0; i < left.Fields.Count; i++)
        {
            var a = left.Fields[i];
            var b = right.Fields[i];
            if (a.Name != b.Name || a.DataType.Key != b.DataType.Key || a.Rank != b.Rank
                || a.XmlNamespaceUri != b.XmlNamespaceUri || a.IsOptional != b.IsOptional || a.AllowSubtypes != b.AllowSubtypes)
                return false;
        }
        return true;
    }

    /// <summary>模型目标名或诊断提供稳定哈希，实际等价性由完整依赖比较确定。</summary>
    public int GetHashCode(UaModelEmission value) => StringComparer.Ordinal.GetHashCode(value.Error ?? value.Input.Name);
}
