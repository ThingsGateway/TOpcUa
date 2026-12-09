using System;
using System.Collections.Generic;
using System.Linq;

namespace TGateway.OpcUa.Generators;

/// <summary>已验证模型批次共用的编译期索引，整批输出结束即释放，不持有Compilation或符号。</summary>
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
}
