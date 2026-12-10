using System;
using System.Collections.Generic;
using System.Linq;

namespace TGateway.OpcUa.Generators;

/// <summary>索引已链接类型的 CLR 归属与子类型闭包，单文件输出只持有其引用范围。</summary>
internal sealed class UaTypedModelIndex
{
    /// <summary>完整URI身份到类型定义的索引，构造后各模型输出只读使用。</summary>
    internal Dictionary<string, UaModelType> Types { get; } = new(StringComparer.Ordinal);

    /// <summary>类型所属的完整CLR绑定名在批次中固定，跨文件生成共用相同身份映射。</summary>
    internal Dictionary<string, string> Owners { get; } = new(StringComparer.Ordinal);

    /// <summary>包含子类型字段的传递闭包只求解一次，不随单模型输出修改。</summary>
    internal HashSet<string> SubtypedTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>保留原模型和字段遍历顺序，共享旧有闭包算法而不改变生成代码。</summary>
    internal UaTypedModelIndex(IReadOnlyList<UaModelInput> inputs, IReadOnlyList<UaNodeSetModel> models)
    {
        for (var index = 0; index < models.Count; index++)
        {
            foreach (var type in models[index].Types.Values)
            {
                Types.Add(type.DataTypeId.Key, type);
                Owners.Add(type.DataTypeId.Key, "global::" + inputs[index].Namespace + "." + inputs[index].Name);
            }
        }
        bool changed;
        do
        {
            changed = false;
            foreach (var type in Types.Values)
            {
                if (type.Fields.Any(field => field.AllowSubtypes || SubtypedTypes.Contains(field.DataType.Key)))
                    changed |= SubtypedTypes.Add(type.DataTypeId.Key);
            }
        } while (changed);
    }

    /// <summary>单文件的引用索引从全批已验证结果投影，保持相同的 URI 比较语义。</summary>
    private UaTypedModelIndex() { }

    /// <summary>普通字段只需所属类型与其父链。直接子类型字段的验证器遍历全部已知编码，必须借用本代整批索引。</summary>
    internal UaTypedModelIndex ForOutput(UaLinkedModel model, out bool usesAllEncodings)
    {
        usesAllEncodings = model.Types.Values.Any(static type => type.Fields.Any(static field => field.AllowSubtypes));
        if (usesAllEncodings || model.Types.Count == Types.Count) return this;
        var result = new UaTypedModelIndex();
        foreach (var type in model.Types.Values)
        {
            if (SubtypedTypes.Contains(type.DataTypeId.Key)) result.SubtypedTypes.Add(type.DataTypeId.Key);
            foreach (var field in type.Fields)
            {
                var id = field.DataType;
                while (Types.TryGetValue(id.Key, out var dependency) && !result.Types.ContainsKey(id.Key))
                {
                    result.Types.Add(id.Key, dependency);
                    result.Owners.Add(id.Key, Owners[id.Key]);
                    if (SubtypedTypes.Contains(id.Key)) result.SubtypedTypes.Add(id.Key);
                    if (dependency.BaseDataTypeId == null) break;
                    id = dependency.BaseDataTypeId;
                }
            }
        }
        return result;
    }
}
