using System;
using System.Globalization;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备原 Union 操作共用的本库模型、已选分支和独立副本。</summary>
internal sealed partial class UnionValueBenchmarks
{
    /// <summary>注册模型仅在准备阶段执行，正式创建、切换、编解码和比较保持原方法。</summary>
    internal void Prepare()
    {
        var fields = new UaFieldDescriptor[FieldCount];
        for (var index = 0; index < fields.Length; index++)
            fields[index] = new UaFieldDescriptor("Field" + index.ToString(CultureInfo.InvariantCulture), UaNodeIds.String);
        _descriptor = new UaTypeDescriptor(new UaNodeId("Choice", ModelNamespaceIndex), new UaNodeId("Choice.Binary", ModelNamespaceIndex),
            "Choice", UaTypeKind.Union, fields, namespaceUri: ModelNamespace);
        _registry = new UaComplexTypeRegistry();
        _registry.Register(new[] { _descriptor });
        _value = FoundationCreateSelected();
        _encoded = _registry.Encode(_value);
        _copy = FoundationClone();
    }
}
