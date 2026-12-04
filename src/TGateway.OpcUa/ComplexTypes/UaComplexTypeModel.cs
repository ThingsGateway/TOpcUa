using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGateway.OpcUa;

/// <summary>
/// 一个稳定 URI 和版本下的完整类型集合，描述器已绑定当前会话索引，安装后不保留调用方集合。
/// </summary>
public sealed class UaComplexTypeModel
{
    /// <summary>
    /// 单模型的类型预算；多个模型的总量还受目标注册表容量限制。
    /// </summary>
    public const int MaximumTypes = 10000;

    /// <summary>
    /// 复制本模型的类型及抽象父计划，拒绝重复身份、混合 URI 或同一 URI 的不同会话索引。
    /// </summary>
    public UaComplexTypeModel(string modelUri, string version, IEnumerable<UaTypeDescriptor> descriptors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(descriptors);
        if (modelUri == UaBinarySchema.UaNamespaceUri)
        {
            throw new ArgumentException("A custom model cannot own the standard UA namespace.", nameof(modelUri));
        }
        var types = new List<UaTypeDescriptor>();
        var identities = new HashSet<UaNodeId>();
        ushort? namespaceIndex = null;
        foreach (var descriptor in descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (types.Count >= MaximumTypes || descriptor.NamespaceUri != modelUri || descriptor.DataTypeId.NamespaceIndex == 0
                || namespaceIndex.HasValue && namespaceIndex.Value != descriptor.DataTypeId.NamespaceIndex
                || !identities.Add(descriptor.DataTypeId))
            {
                throw new ArgumentException("Model descriptors must have unique identities in one bound namespace within the type budget.", nameof(descriptors));
            }
            namespaceIndex = descriptor.DataTypeId.NamespaceIndex;
            types.Add(descriptor);
        }
        if (types.Count == 0)
        {
            throw new ArgumentException("A type model must contain at least one concrete descriptor.", nameof(descriptors));
        }
        ModelUri = modelUri;
        Version = version;
        Descriptors = types.AsReadOnly();
    }

    /// <summary>
    /// 本模型拥有的数据类型命名空间，也是替换和移除时的稳定身份。
    /// </summary>
    public string ModelUri { get; }

    /// <summary>
    /// 调用方声明的模型版本；替换必须显式提交，不以字符串大小推断版本先后。
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// 当前模型的独占只读集合，描述器本身及其字段计划不可变。
    /// </summary>
    public ReadOnlyCollection<UaTypeDescriptor> Descriptors { get; }
}
