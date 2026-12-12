using System;
using System.Collections.Generic;
using System.Linq;

namespace TOpcUa;

/// <summary>保存一个节点声明及其完整类型依赖，命名空间按源会话的 URI 快照解释。</summary>
public sealed class UaComplexTypeSnapshot
{
    /// <summary>复制节点所需的依赖闭包，采集连接退出不会使已导出的模型失效。</summary>
    public UaComplexTypeSnapshot(UaNodeId dataTypeId, IReadOnlyList<string> namespaceUris, IEnumerable<UaTypeDescriptor> descriptors)
    {
        var available = new Dictionary<UaNodeId, UaTypeDescriptor>();
        foreach (var descriptor in descriptors)
        {
            if (available.Count == UaComplexTypeModel.MaximumTypes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The type snapshot exceeds its type budget.");
            available.Add(descriptor.DataTypeId, descriptor);
        }
        var selected = new Dictionary<UaNodeId, UaTypeDescriptor>();
        var pending = new Stack<UaNodeId>();
        pending.Push(dataTypeId);
        while (pending.TryPop(out var id))
        {
            if (selected.ContainsKey(id) || !available.TryGetValue(id, out var descriptor)) continue;
            selected.Add(id, descriptor);
            pending.Push(descriptor.BaseDataTypeId);
            foreach (var field in descriptor.Fields) pending.Push(field.DataTypeId);
        }
        if (!selected.ContainsKey(dataTypeId)) throw new ArgumentException("The node data type is absent from the model.", nameof(dataTypeId));
        DataTypeId = dataTypeId;
        DataType = selected[dataTypeId];
        NamespaceUris = Array.AsReadOnly(namespaceUris.ToArray());
        Descriptors = Array.AsReadOnly(selected.Values.ToArray());
    }

    /// <summary>源会话内的节点声明；导入目标后按 URI 重绑。</summary>
    public UaNodeId DataTypeId { get; }
    /// <summary>根类型的固定描述器实例，用于识别源目录是否已经换代。</summary>
    public UaTypeDescriptor DataType { get; }
    /// <summary>包含标准命名空间的源目录，不能与目标服务器的数字索引混用。</summary>
    public IReadOnlyList<string> NamespaceUris { get; }
    /// <summary>模型字段和继承的闭包，描述器均不可变。</summary>
    public IReadOnlyList<UaTypeDescriptor> Descriptors { get; }
}
