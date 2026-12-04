using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 服务器启动时固定的授权配置快照，节点默认值只编译一次，动态角色仍由当前宿主回调解析。
/// </summary>
internal sealed class UaAuthorizationPolicy
{
    /// <summary>
    /// 宿主拥有账户到角色的实时映射，不保存未经认证请求中的权限声明。
    /// </summary>
    internal Func<UaAuthenticatedUser, ReadOnlyMemory<UaNodeId>>? ResolveRoles { get; }

    /// <summary>
    /// 自定义命名空间的第一层默认许可，不用于标准命名空间。
    /// </summary>
    internal UaRolePermissions? DefaultPermissions { get; }

    /// <summary>
    /// 按同一角色与第一层求交的默认用户许可。
    /// </summary>
    internal UaRolePermissions? DefaultUserPermissions { get; }

    /// <summary>
    /// 自定义节点未显式声明时采用的固定安全限制。
    /// </summary>
    internal AccessRestrictionType DefaultRestrictions { get; }

    /// <summary>
    /// 先完整验证安全位并复制两份权限表，失败不产生可用于监听的半成配置。
    /// </summary>
    internal UaAuthorizationPolicy(UaAuthorizationOptions options)
    {
        ValidateRestrictions(options.DefaultAccessRestrictions);
        ResolveRoles = options.ResolveRoles;
        DefaultPermissions = options.DefaultRolePermissions == null ? null : new UaRolePermissions(options.DefaultRolePermissions);
        DefaultUserPermissions = options.DefaultUserRolePermissions == null ? null : new UaRolePermissions(options.DefaultUserRolePermissions);
        DefaultRestrictions = options.DefaultAccessRestrictions;
    }

    /// <summary>
    /// AccessRestrictions只接受标准的签名、加密、会话及浏览适用四个位。
    /// </summary>
    internal static void ValidateRestrictions(AccessRestrictionType value)
    {
        const AccessRestrictionType valid = AccessRestrictionType.SigningRequired | AccessRestrictionType.EncryptionRequired
            | AccessRestrictionType.SessionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
        if ((value & ~valid) != 0)
            throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "The node access restriction mask contains reserved bits.");
    }
}
