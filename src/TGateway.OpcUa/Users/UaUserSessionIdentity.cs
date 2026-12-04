using System;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一次用户名激活实际验证过的账户与凭据版本，不靠Subject字符串重新推测证明。</summary>
internal sealed class UaUserSessionIdentity
{
    /// <summary>认证与实时账户状态始终来自同一个显式管理器。</summary>
    internal UaUserManager Manager { get; }
    /// <summary>验证成功后固定原记录，提交激活前不能被同名新凭据替代。</summary>
    internal UaManagedUser? Record { get; private set; }
    /// <summary>本次激活的改密限制固定到下一次激活，成功改密不自动提升旧上下文。</summary>
    internal bool RestrictedAtActivation { get; private set; }
    /// <summary>当前激活一旦观察到管理员要求改密，清除配置位也不会自动恢复该激活的角色。</summary>
    private int _observedRestriction;

    /// <summary>每次激活创建一个证明，密码只借用于同步验证回调。</summary>
    internal UaUserSessionIdentity(UaUserManager manager) => Manager = manager;

    /// <summary>严格认证取得实际记录，记录换代、禁用或删除均不能接纳旧密码。</summary>
    internal bool Validate(string name, ReadOnlySpan<byte> password)
    {
        Record = Manager.Authenticate(name, password);
        RestrictedAtActivation = Record != null && (Record.Credential.Flags & UserConfigurationMask.MustChangePassword) != 0;
        return Record != null;
    }

    /// <summary>每次数据访问检查账户身份，删除后同名重建和禁用后重启用均不能复活旧会话。</summary>
    internal uint Check() => Manager.IsCurrent(this) ? UaStatusCodes.Good : UaStatusCodes.BadSessionClosed;
    /// <summary>管理员后续要求改密立即收窄现有权限，解除限制仍需重新激活。</summary>
    internal bool IsRestricted
    {
        get
        {
            if (RestrictedAtActivation || Volatile.Read(ref _observedRestriction) != 0) return true;
            if (!Manager.RequiresPasswordChange(this)) return false;
            Volatile.Write(ref _observedRestriction, 1); return true;
        }
    }
}

/// <summary>不可变账户记录与运行时账户代次；普通凭据更新保持代次，撤销后生成新代次。</summary>
internal sealed record UaManagedUser(UaStoredUser Credential, object Account);
