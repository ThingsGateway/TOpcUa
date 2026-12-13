using System;
using System.Collections.Generic;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 已激活身份的授权边界，节点声明与动态角色在每次数据访问前求交，宿主可信本地调用可不提供此上下文。
/// </summary>
internal sealed class UaAuthorizationContext
{
    /// <summary>
    /// 模型及类型可见性只从当前服务器读取，不跨实例共享可变状态。
    /// </summary>
    private readonly UaAddressSpace _space;

    /// <summary>
    /// 不可变默认表与宿主动态角色回调，空值保持无声明节点原有行为。
    /// </summary>
    private readonly UaAuthorizationPolicy? _policy;

    /// <summary>
    /// 当前安全通道模式在物理连接内固定，不由服务请求中的字段替换。
    /// </summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>
    /// 用户证书凭据到期同时限制后台采样，不能只在下一次服务请求才发现过期。
    /// </summary>
    private readonly DateTime _expiryUtc;

    /// <summary>
    /// 凭据期限使用当前服务器的同一时间来源。
    /// </summary>
    private readonly TimeProvider _clock;

    /// <summary>
    /// 会话关闭或重新激活后旧在途上下文立即失效，不能被迟到历史或监控任务继续使用。
    /// </summary>
    private int _retired;

    /// <summary>已验证的通道和证书资料只在激活时构造，订阅沿用同一不可变证明。</summary>
    private readonly UaRoleSessionIdentity? _roleIdentity;
    /// <summary>稳定目录代次的解析缓存按认证上下文拥有，角色或图变更后立即失效。</summary>
    private UaRoleResolution? _roleResolution;
    /// <summary>用户名管理器实际验证的账户证明，受限身份不调用宿主或目录的附加授予。</summary>
    internal UaUserSessionIdentity? ManagedUser { get; }
    /// <summary>用户Push信任的实际认证证明，订阅与原会话共享撤权状态而不借用会话锁。</summary>
    internal UaUserCertificateSessionIdentity? CertificateUser { get; }

    /// <summary>
    /// 提供给方法与角色provider的只读主体，创建前已经完成密码或证书证明。
    /// </summary>
    internal UaAuthenticatedUser User { get; }

    /// <summary>
    /// 为一次成功激活固定主体及安全边界，不保留账户密码或用户签名。
    /// </summary>
    internal UaAuthorizationContext(UaAddressSpace space, UaAuthorizationPolicy? policy, UaAuthenticatedUser user,
        MessageSecurityMode mode, TimeProvider clock, DateTime expiryUtc = default, UaRoleSessionIdentity? roleIdentity = null,
        UaUserSessionIdentity? managedUser = null, UaUserCertificateSessionIdentity? certificateUser = null)
    {
        _space = space;
        _policy = policy;
        User = user;
        _mode = mode;
        _clock = clock;
        _expiryUtc = expiryUtc == default ? DateTime.MaxValue : expiryUtc;
        _roleIdentity = roleIdentity;
        ManagedUser = managedUser;
        CertificateUser = certificateUser;
    }

    /// <summary>
    /// 节点存在性和凭据期限先于访问；类型层级的标准可见操作豁免节点角色和访问限制，副作用仍完整校验。
    /// </summary>
    internal uint Check(UaNode node, PermissionType permission, bool allowCompletedRemoval = false)
    {
        if (CheckIdentity() is var identityStatus && identityStatus != UaStatusCodes.Good) return identityStatus;
        if (node.IsDeleted && !allowCompletedRemoval) return UaStatusCodes.BadNodeIdUnknown;
        if (_expiryUtc != DateTime.MaxValue && _clock.GetUtcNow().UtcDateTime > _expiryUtc)
            return UaStatusCodes.BadIdentityTokenInvalid;
        var denied = UaStatusCodes.Good;
        UaNamespaceMetadataSnapshot? defaults;
        try { defaults = NamespaceDefaults(node); }
        catch (UaException exception) { return exception.StatusCode; }
        var restrictions = node.AccessRestrictions ?? defaults?.Metadata.DefaultAccessRestrictions ?? node.ModelAccessRestrictions
            ?? (node.NodeId.NamespaceIndex == 0 ? default : _policy?.DefaultRestrictions ?? default);
        if (permission != PermissionType.Browse || (restrictions & AccessRestrictionType.ApplyRestrictionsToBrowse) != 0)
        {
            if ((restrictions & AccessRestrictionType.SessionRequired) != 0 && User.SessionToken.IsNull)
                denied = UaStatusCodes.BadSessionIdInvalid;
            else if ((restrictions & AccessRestrictionType.SigningRequired) != 0 && _mode == MessageSecurityMode.None
                || (restrictions & AccessRestrictionType.EncryptionRequired) != 0 && _mode != MessageSecurityMode.SignAndEncrypt)
                denied = UaStatusCodes.BadSecurityModeInsufficient;
        }
        if (denied == UaStatusCodes.Good)
        {
            denied = UaStatusCodes.BadUserAccessDenied;
            try
            {
                if ((Permissions(node, defaults) & permission) == permission)
                {
                    var status = node.CheckContextAccess(this, permission);
                    return CheckIdentity() is var currentStatus && currentStatus != UaStatusCodes.Good ? currentStatus : status;
                }
            }
            catch (UaException exception) { denied = exception.StatusCode; }
        }
        const PermissionType visibility = PermissionType.Browse | PermissionType.Read | PermissionType.ReadRolePermissions;
        if (CheckIdentity() is var finalStatus && finalStatus != UaStatusCodes.Good) return finalStatus;
        if ((permission & ~visibility) == 0 && _space.IsTypeHierarchyNode(node.NodeId))
            return UaStatusCodes.Good;
        return denied;
    }

    /// <summary>历史事件每次交付前复核当前事件类型及来源节点；缺失节点不具备接收权限。</summary>
    internal bool CanReceiveHistoricalEvent(UaEvent value)
        => _space.TryGetNode(value.EventType, out var type) && Check(type!, PermissionType.ReceiveEvents) == UaStatusCodes.Good
            && _space.TryGetNode(value.SourceNode, out var source) && Check(source!, PermissionType.ReceiveEvents) == UaStatusCodes.Good;

    /// <summary>
    /// 停止旧代的所有数据授权，已取得主体字符串的审计记录仍保持原身份。
    /// </summary>
    internal void Retire() => Volatile.Write(ref _retired, 1);

    /// <summary>每次授权复核当前凭据；信任变更后不能沿用旧用户链或后台采样权限。</summary>
    private uint CheckIdentity()
    {
        if (Volatile.Read(ref _retired) != 0) return UaStatusCodes.BadSessionClosed;
        if (ManagedUser?.Check() is { } status && status != UaStatusCodes.Good) return status;
        return CertificateUser?.Check() ?? UaStatusCodes.Good;
    }

    /// <summary>
    /// 订阅在保留会话关闭后仍按最后认证主体采样，独立寿命保留角色和凭据期限检查。
    /// </summary>
    internal UaAuthorizationContext ForSubscription() => new(_space, _policy, User, _mode, _clock, _expiryUtc, _roleIdentity, ManagedUser, CertificateUser);

    /// <summary>普通诊断允许拥有会话读取；跨会话仅加密通道上的SecurityAdmin可见，安全正文始终要求加密。</summary>
    internal uint CheckDiagnostics(UaNodeId owner, bool security)
    {
        if (CheckIdentity() is var status && status != UaStatusCodes.Good) return status;
        if (security && _mode != MessageSecurityMode.SignAndEncrypt) return UaStatusCodes.BadSecurityModeInsufficient;
        if (!owner.IsNull && owner == User.SessionToken) return UaStatusCodes.Good;
        if (_mode == MessageSecurityMode.SignAndEncrypt)
        {
            foreach (var role in Roles().Span)
                if (role == UaNodeIds.WellKnownRoleSecurityAdmin) return UaStatusCodes.Good;
            foreach (var role in ManagedRoles().Span)
                if (role == UaNodeIds.WellKnownRoleSecurityAdmin) return UaStatusCodes.Good;
        }
        return UaStatusCodes.BadUserAccessDenied;
    }

    /// <summary>
    /// 管理和事件调用按当前模型解析目标，拒绝未知或已卸载节点。
    /// </summary>
    internal uint Check(UaNodeId id, PermissionType permission)
        => _space.TryGetNode(id, out var node) ? Check(node!, permission) : UaStatusCodes.BadNodeIdUnknown;

    /// <summary>
    /// 两层表按相同角色先求交，再对当前角色求并集；无声明时不分配角色快照。
    /// </summary>
    internal PermissionType Permissions(UaNode node) => Permissions(node, NamespaceDefaults(node));

    /// <summary>三项均有显式有效声明时无需读取下层默认值，外部元数据故障不能压过完整节点合同。</summary>
    private UaNamespaceMetadataSnapshot? NamespaceDefaults(UaNode node)
        => node.AccessRestrictions != null && node.RolePermissions is { IsEmpty: false } && node.UserRolePermissions is { IsEmpty: false }
            ? null : _space.NamespaceMetadata?.Defaults(node.NodeId.NamespaceIndex);

    /// <summary>一次访问固定同一默认快照，模式校验与角色求交不会读取两个不同发布代次。</summary>
    private PermissionType Permissions(UaNode node, UaNamespaceMetadataSnapshot? defaults)
    {
        Select(node, defaults, out var declared, out var user);
        if (declared == null && user == null) return UaRolePermissions.All;
        var result = ForRole(ImplicitRole(), declared, user);
        foreach (var role in Roles().Span)
            result |= ForRole(role, declared, user);
        foreach (var role in ManagedRoles().Span)
            result |= ForRole(role, declared, user);
        return ManagedUser?.IsRestricted == true ? ForRole(UaNodeIds.WellKnownRoleAnonymous, declared, user) : result;
    }

    /// <summary>
    /// 当前身份的权限属性只公布其持有角色的有效交集，不泄漏其他账户的角色分配。
    /// </summary>
    internal UaExtensionObject[] UserPermissions(UaNode node)
    {
        Select(node, NamespaceDefaults(node), out var declared, out var user);
        var roles = Roles();
        var result = new List<UaExtensionObject>(roles.Length + 1);
        var seen = new HashSet<UaNodeId>();
        var implicitRole = ImplicitRole();
        seen.Add(implicitRole);
        result.Add(UaMessageEncoding.EncodeExtension(new RolePermissionType
        {
            RoleId = implicitRole,
            Permissions = ForRole(implicitRole, declared, user)
        }));
        foreach (var role in roles.Span)
            if (seen.Add(role))
                result.Add(UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = role, Permissions = ForRole(role, declared, user) }));
        foreach (var role in ManagedRoles().Span)
            if (seen.Add(role))
                result.Add(UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = role, Permissions = ForRole(role, declared, user) }));
        return result.ToArray();
    }

    /// <summary>
    /// 节点显式表优先于当前命名空间，导入模型和服务器默认只在前层缺省时使用；空表继续回退。
    /// </summary>
    private void Select(UaNode node, UaNamespaceMetadataSnapshot? defaults, out UaRolePermissions? declared, out UaRolePermissions? user)
    {
        declared = node.RolePermissions is { IsEmpty: false } roles ? roles : defaults?.RolePermissions is { IsEmpty: false } namespaceRoles ? namespaceRoles
            : node.ModelRolePermissions is { IsEmpty: false } modelRoles ? modelRoles : node.NodeId.NamespaceIndex == 0 ? null : _policy?.DefaultPermissions;
        user = node.UserRolePermissions is { IsEmpty: false } users ? users : defaults?.UserRolePermissions is { IsEmpty: false } namespaceUsers ? namespaceUsers
            : node.NodeId.NamespaceIndex == 0 ? null : _policy?.DefaultUserPermissions;
        if (declared?.IsEmpty == true) declared = null;
        if (user?.IsEmpty == true) user = null;
    }

    /// <summary>
    /// 匿名与已认证主体的隐式标准角色分离，附加角色由宿主显式授予。
    /// </summary>
    private UaNodeId ImplicitRole() => User.TokenType == UserTokenType.Anonymous || ManagedUser?.IsRestricted == true
        ? UaNodeIds.WellKnownRoleAnonymous : UaNodeIds.WellKnownRoleAuthenticatedUser;

    /// <summary>
    /// provider失败、超量或空角色均拒绝本次授权，不缓存失败或自动恢复为匿名权限。
    /// </summary>
    private ReadOnlyMemory<UaNodeId> Roles()
    {
        if (ManagedUser?.IsRestricted == true) return default;
        try
        {
            var roles = _policy?.ResolveRoles?.Invoke(User) ?? default;
            if (roles.Length > UaRolePermissions.MaximumRoles)
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The role provider exceeded its role limit.");
            foreach (var role in roles.Span)
                if (role.IsNull) throw new UaException(UaStatusCodes.BadUserAccessDenied, "The role provider returned a null role.");
            return ManagedUser?.IsRestricted == true ? default : roles;
        }
        catch (Exception exception)
        {
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The role provider could not resolve the authenticated user.", exception);
        }
    }

    /// <summary>目录解析失败保留拒绝状态，稳定映射复用同一会话缓存，动态claims仍即时重新验证。</summary>
    private ReadOnlyMemory<UaNodeId> ManagedRoles()
    {
        if (ManagedUser?.IsRestricted == true) return default;
        if (_space.RoleManager is not { } manager) return default;
        try
        {
            var resolution = manager.Resolve(User, CertificateUser?.RoleIdentity ?? _roleIdentity, Volatile.Read(ref _roleResolution));
            Volatile.Write(ref _roleResolution, resolution);
            return ManagedUser?.IsRestricted == true ? default : resolution.Roles;
        }
        catch (Exception exception) { throw new UaException(UaStatusCodes.BadUserAccessDenied, "The role directory could not resolve the authenticated user.", exception); }
    }

    /// <summary>
    /// 任一层未声明时使用另一层；两层存在时必须是同一角色在两层都获得许可。
    /// </summary>
    private static PermissionType ForRole(UaNodeId role, UaRolePermissions? declared, UaRolePermissions? user)
        => (declared?.Get(role) ?? UaRolePermissions.All) & (user?.Get(role) ?? UaRolePermissions.All);
}
