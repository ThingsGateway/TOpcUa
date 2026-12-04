using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 独立服务器的角色解析和自定义命名空间默认权限；不改变未配置节点的既有访问策略。
/// </summary>
public sealed class UaAuthorizationOptions
{
    /// <summary>
    /// 按已认证主体解析附加角色，每次授权即时调用；返回内存需在本次同步读取期间保持稳定。
    /// </summary>
    public Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>>? ResolveRoles { get; init; }

    /// <summary>
    /// 自定义命名空间节点没有非空RolePermissions时采用的默认值，启动时深复制并编译。
    /// </summary>
    public RolePermissionType[]? DefaultRolePermissions { get; init; }

    /// <summary>
    /// 自定义命名空间节点没有非空UserRolePermissions时采用的第二层限制，按同一角色求交。
    /// </summary>
    public RolePermissionType[]? DefaultUserRolePermissions { get; init; }

    /// <summary>
    /// 自定义命名空间节点没有显式安全限制时采用的要求，namespace0只采用节点自身声明。
    /// </summary>
    public AccessRestrictionType DefaultAccessRestrictions { get; init; }
}
