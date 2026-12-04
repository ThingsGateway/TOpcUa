using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGateway.OpcUa;

/// <summary>
/// 已安装地址空间模型的独占目录快照，节点索引绑定当前服务器命名空间，旧快照不随替换改变。
/// </summary>
public sealed class UaAddressSpaceModel
{
    /// <summary>
    /// 安装时固定模型元数据和节点所有权，外部代码不能修改事务目录。
    /// </summary>
    internal UaAddressSpaceModel(string modelUri, string version, DateTime? publicationDate,
        IEnumerable<UaModelRequirement> requiredModels, IEnumerable<UaNodeId> nodes)
    {
        ModelUri = modelUri;
        Version = version;
        PublicationDate = publicationDate;
        RequiredModels = new List<UaModelRequirement>(requiredModels).AsReadOnly();
        Nodes = new List<UaNodeId>(nodes).AsReadOnly();
    }

    /// <summary>
    /// 模型 URI 是替换、卸载和依赖校验使用的稳定身份。
    /// </summary>
    public string ModelUri { get; }

    /// <summary>
    /// 来源声明的版本文本，不按字符串大小推断版本先后。
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// 来源可选的 UTC 发布日期，用于验证依赖的最低发布时间。
    /// </summary>
    public DateTime? PublicationDate { get; }

    /// <summary>
    /// 来源声明的外部模型依赖，标准命名空间由服务器自身提供。
    /// </summary>
    public ReadOnlyCollection<UaModelRequirement> RequiredModels { get; }

    /// <summary>
    /// 本模型拥有的节点身份，不将被引用的其它模型节点纳入卸载。
    /// </summary>
    public ReadOnlyCollection<UaNodeId> Nodes { get; }
}

/// <summary>
/// 所需模型的稳定 URI、来源版本及最低发布日；未声明的版本和日期保留为空。
/// </summary>
public readonly record struct UaModelRequirement(string ModelUri, string? Version = null, DateTime? PublicationDate = null);
