using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 将本次解码独占的值绑定目标目录，标准字段由生成计划遍历，未知 XML 正文保持不透明。
/// </summary>
internal sealed class UaNamespaceMapping
{
    /// <summary>
    /// 索引表归单次绑定所有，构造完成后不再改变。
    /// </summary>
    private readonly ushort[] _indexes;

    /// <summary>
    /// 正文编解码与字段遍历使用模型的统一深度和分配预算。
    /// </summary>
    private readonly UaEncodingLimits _limits;

    /// <summary>
    /// 源服务器索引映射在 NodeSet 绑定阶段按 URI 建立，普通值映射没有此目录。
    /// </summary>
    private readonly uint[]? _servers;

    /// <summary>
    /// 远程目标必须使用源目录的绝对命名空间 URI，不能保留只在本文件有效的 namespace 数字。
    /// </summary>
    private readonly IReadOnlyList<string>? _sourceNamespaces;

    /// <summary>
    /// 嵌套包装和内联结构共享计数，不在 ExtensionObject 边界重置。
    /// </summary>
    private int _depth;

    /// <summary>
    /// 源目录完全相同时可以保留不透明 Binary 正文。
    /// </summary>
    private readonly bool _changed;

    /// <summary>
    /// 映射器仅在当前模型事务使用，不跨并发绑定共享。
    /// </summary>
    internal UaNamespaceMapping(ushort[] indexes, UaEncodingLimits limits, uint[]? servers = null, IReadOnlyList<string>? sourceNamespaces = null)
    {
        _indexes = indexes;
        _limits = limits;
        _servers = servers;
        _sourceNamespaces = sourceNamespaces;
        for (var index = 0; index < indexes.Length; index++) _changed |= indexes[index] != index;
        if (servers != null)
            for (var index = 0; index < servers.Length; index++) _changed |= servers[index] != index;
    }

    /// <summary>
    /// 四种身份只替换目录索引，缺失源索引不能误绑定目标已有 URI。
    /// </summary>
    internal UaNodeId Map(UaNodeId value)
    {
        if (value.NamespaceIndex >= _indexes.Length)
            throw new UaException(UaStatusCodes.BadNodeIdInvalid, "A model value uses an unknown source namespace index.");
        var index = _indexes[value.NamespaceIndex];
        if (index == value.NamespaceIndex) return value;
        return value.Kind switch
        {
            0 => new UaNodeId(value.NumericIdentifier, index),
            1 => new UaNodeId(value.StringIdentifier!, index),
            2 => new UaNodeId(value.GuidIdentifier, index),
            _ => new UaNodeId(value.OpaqueIdentifier.Span, index)
        };
    }

    /// <summary>
    /// 绝对 URI 和远程服务器归属保持完整，本地索引才使用模型目录。
    /// </summary>
    internal UaExpandedNodeId Map(UaExpandedNodeId value)
    {
        if (value.ServerIndex == 0) return value.NamespaceUri != null ? value : value with { NodeId = Map(value.NodeId) };
        if (_servers == null || value.ServerIndex >= _servers.Length)
            throw new UaException(UaStatusCodes.BadTargetNodeIdInvalid, "A model value uses an unknown source server index.");
        var server = _servers[value.ServerIndex];
        if (server == 0 && value.NamespaceUri == null) return new UaExpandedNodeId(Map(value.NodeId));
        var uri = value.NamespaceUri;
        if (uri == null)
        {
            if (_sourceNamespaces == null || value.NodeId.NamespaceIndex >= _sourceNamespaces.Count)
                throw new UaException(UaStatusCodes.BadNodeIdInvalid, "A remote model value uses an unknown source namespace.");
            uri = _sourceNamespaces[value.NodeId.NamespaceIndex];
        }
        var id = value.NodeId.Kind switch
        {
            0 => new UaNodeId(value.NodeId.NumericIdentifier),
            1 => new UaNodeId(value.NodeId.StringIdentifier!),
            2 => new UaNodeId(value.NodeId.GuidIdentifier),
            _ => new UaNodeId(value.NodeId.OpaqueIdentifier.Span)
        };
        return new(id, uri, server);
    }

    /// <summary>
    /// 限定名共享相同目录校验，空名称也不能绕过索引边界。
    /// </summary>
    internal UaQualifiedName Map(UaQualifiedName value)
    {
        if (value.NamespaceIndex >= _indexes.Length)
            throw new UaException(UaStatusCodes.BadBrowseNameInvalid, "A model value uses an unknown source name namespace.");
        return value with { NamespaceIndex = _indexes[value.NamespaceIndex] };
    }

    /// <summary>
    /// 保留数值、时标和矩阵形状，只遍历实际协议身份与嵌套包装。
    /// </summary>
    internal UaVariant Map(UaVariant value)
    {
        Enter();
        try
        {
            if (value.Value == null) return value;
            if (value.IsArray)
            {
                switch (value.Type)
                {
                    case UaBuiltInType.NodeId: MapArray((UaNodeId[])value.Value, Map); break;
                    case UaBuiltInType.ExpandedNodeId: MapArray((UaExpandedNodeId[])value.Value, Map); break;
                    case UaBuiltInType.QualifiedName: MapArray((UaQualifiedName[])value.Value, Map); break;
                    case UaBuiltInType.ExtensionObject: MapArray((UaExtensionObject[])value.Value, Map); break;
                    case UaBuiltInType.Variant: MapArray((UaVariant[])value.Value, Map); break;
                    case UaBuiltInType.DataValue: MapArray((UaDataValue[])value.Value, Map); break;
                }
                return value;
            }
            return value.Type switch
            {
                UaBuiltInType.NodeId => value with { Value = Map((UaNodeId)value.Value) },
                UaBuiltInType.ExpandedNodeId => value with { Value = Map((UaExpandedNodeId)value.Value) },
                UaBuiltInType.QualifiedName => value with { Value = Map((UaQualifiedName)value.Value) },
                UaBuiltInType.ExtensionObject => value with { Value = Map((UaExtensionObject)value.Value) },
                UaBuiltInType.Variant => value with { Value = Map((UaVariant)value.Value) },
                UaBuiltInType.DataValue => value with { Value = Map((UaDataValue)value.Value) },
                _ => value
            };
        }
        finally { _depth--; }
    }

    /// <summary>
    /// 仅转换存在的 Variant，完整保留品质、双时标和皮秒。
    /// </summary>
    internal UaDataValue Map(UaDataValue value) => value.Value is { } body ? value with { Value = Map(body) } : value;

    /// <summary>
    /// 已知标准 Binary 正文按生成字段转换；索引变化时未知 Binary 明确拒绝，XML 正文逐字节保留。
    /// </summary>
    internal UaExtensionObject Map(UaExtensionObject value)
    {
        var id = Map(value.EncodingId);
        if (!_changed || value.Encoding != UaExtensionObjectEncodings.Binary || value.Body == null)
            return value with { EncodingId = id };
        Enter();
        try
        {
            var model = UaMessageEncoding.DecodeExtension(value, _limits);
            if (model == null)
                throw new UaException(UaStatusCodes.BadNotSupported, "An opaque Binary model value cannot be rebound to a changed namespace table.");
            UaProtocolCodec.RemapNamespaces(model, this);
            return UaMessageEncoding.EncodeExtension(model, _limits);
        }
        finally { _depth--; }
    }

    /// <summary>
    /// 内联标准结构受同一深度预算限制，null 字段保持缺失。
    /// </summary>
    internal void MapModel(IUaEncodable? value)
    {
        if (value == null) return;
        Enter();
        try { UaProtocolCodec.RemapNamespaces(value, this); }
        finally { _depth--; }
    }

    /// <summary>
    /// 数组已由本次解码取得所有权，原地转换避免再次复制完整身份数组。
    /// </summary>
    private static void MapArray<T>(T[] values, Func<T, T> map)
    {
        for (var index = 0; index < values.Length; index++) values[index] = map(values[index]);
    }

    /// <summary>
    /// 进入前校验递归上限，失败不改变计数且不触及已经提交的业务值。
    /// </summary>
    private void Enter()
    {
        if (_depth >= _limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The model value namespace mapping depth was exceeded.");
        _depth++;
    }
}
