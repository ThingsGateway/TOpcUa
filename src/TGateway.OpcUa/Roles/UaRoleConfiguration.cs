using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一个角色的完整映射配置；提交时深复制，返回快照不共享可变协议对象。</summary>
public sealed record UaRoleConfiguration
{
    /// <summary>任意一条身份匹配即可候选授予，空集合本身不授予任何角色。</summary>
    public IdentityMappingRuleType[] Identities { get; init; } = Array.Empty<IdentityMappingRuleType>();
    /// <summary>只在已签名且证书验证通过的应用URI中匹配，空集合没有应用附加限制。</summary>
    public string[] Applications { get; init; } = Array.Empty<string>();
    /// <summary>存在应用条目时true表示排除，false表示只包含这些应用。</summary>
    public bool ApplicationsExclude { get; init; } = true;
    /// <summary>端点中默认字段作为通配，存储等价检测仍比较每个字段。</summary>
    public EndpointType[] Endpoints { get; init; } = Array.Empty<EndpointType>();
    /// <summary>存在端点条目时true表示排除，false表示只包含这些端点。</summary>
    public bool EndpointsExclude { get; init; } = true;
    /// <summary>显式允许宿主裁决额外映射，不使空配置自动匹配任何用户。</summary>
    public bool CustomConfiguration { get; init; }
}

/// <summary>面向宿主的独占角色快照，RoleNodeId与BrowseName命名空间分别保持真实来源。</summary>
public sealed record UaRoleInfo(UaNodeId RoleNodeId, UaQualifiedName BrowseName, bool Reserved, bool WellKnown, UaRoleConfiguration Configuration);
