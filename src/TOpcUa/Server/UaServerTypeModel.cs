using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace TOpcUa;

/// <summary>将采集模型按 URI 导入一个服务器，固定编码目录并复用已经安装的相同定义。</summary>
/// <remarks>模型导入由所属服务器生命周期串行调用；已交付的文本上下文可并发使用。</remarks>
public sealed class UaServerTypeModel
{
    /// <summary>类型和编码节点的目标地址空间。</summary>
    private readonly UaAddressSpace _space;
    /// <summary>按源快照缓存已绑定类型，弱键允许旧会话退场后回收模型。</summary>
    private readonly ConditionalWeakTable<UaComplexTypeSnapshot, UaTypeDescriptor> _imports = new();
    /// <summary>目标身份对应的不可变描述器，重新发布目录时保留原对象。</summary>
    private Dictionary<UaNodeId, UaTypeDescriptor> _types = new();
    /// <summary>每次导入发布独立注册表，历史读取的旧上下文不会因增量导入失效。</summary>
    private UaTextEncodingContext _context;

    /// <summary>绑定一个服务器的地址空间；构造时不发布任何新类型。</summary>
    public UaServerTypeModel(UaAddressSpace space)
    {
        _space = space;
        _context = space.TextEncodingContext;
    }

    /// <summary>当前已安装类型的 JSON 编码上下文。</summary>
    public UaTextEncodingContext TextContext => Volatile.Read(ref _context);

    /// <summary>查询目标声明的字段计划，枚举和标量别名据此选择实际存储类型。</summary>
    public UaTypeDescriptor? GetDescriptor(UaNodeId dataTypeId) => _types.GetValueOrDefault(dataTypeId);

    /// <summary>按源 URI 重绑根类型、字段、继承和编码身份，冲突时保留原有模型。</summary>
    /// <remarks>四种 NodeId 标识均按 URI 映射，零命名空间保留标准身份。</remarks>
    public UaNodeId Import(UaComplexTypeSnapshot model, CancellationToken cancellationToken = default)
    {
        if (_imports.TryGetValue(model, out var imported)) return imported.DataTypeId;
        return ImportCore(model, cancellationToken);
    }

    /// <summary>仅首次导入创建 URI 映射和捕获状态，缓存命中路径不分配映射闭包。</summary>
    private UaNodeId ImportCore(UaComplexTypeSnapshot model, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var uri in model.NamespaceUris) _space.RegisterNamespace(uri);
        var source = new UaTextEncodingContext(model.NamespaceUris);
        var target = _space.TextEncodingContext;
        var types = model.Descriptors.Select(descriptor => new UaTypeDescriptor(
            Map(descriptor.DataTypeId), Map(descriptor.BinaryEncodingId), descriptor.Name, descriptor.Kind,
            descriptor.Fields.Select(field => field with { DataTypeId = Map(field.DataTypeId) }), descriptor.EnumStorage,
            descriptor.EnumMembers, descriptor.NamespaceUri, Map(descriptor.XmlEncodingId), descriptor.XmlNamespaceUri,
            Map(descriptor.BaseDataTypeId), descriptor.InheritedFieldCount, descriptor.IsAbstract)).ToArray();
        var combined = new Dictionary<UaNodeId, UaTypeDescriptor>(_types);
        foreach (var type in types) combined.TryAdd(type.DataTypeId, type);
        var registry = new UaComplexTypeRegistry();
        registry.Register(combined.Values);
        var context = new UaTextEncodingContext(target.NamespaceUris, target.ServerUris, modelCodecs: [registry]);
        UaDataTypeModel.EnsureInstalled(_space, types, cancellationToken);
        _types = combined;
        Volatile.Write(ref _context, context);
        var imported = _types[Map(model.DataTypeId)];
        _imports.Add(model, imported);
        return imported.DataTypeId;

        UaNodeId Map(UaNodeId id) => id.NamespaceIndex == 0 ? id : target.ParseNodeId(source.FormatNodeId(id));
    }
}
