using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>用户证书激活后的公开证明，信任换代时同时刷新授权和实际证书链的角色依据。</summary>
internal sealed class UaUserCertificateSessionIdentity
{
    /// <summary>只从当前服务器读取已提交的用户信任，不保存配置事务或私钥。</summary>
    private readonly UaServer _server;
    /// <summary>叶证书由激活边界复制，后台订阅不借用客户端可变数组或原生证书句柄。</summary>
    private readonly byte[] _certificate;
    /// <summary>用户签名使用的实际策略固定至下一次激活。</summary>
    private readonly string _policy;
    /// <summary>只有代次变化才串行执行密码验证，稳定代次仅比较对象身份。</summary>
    private readonly object _gate = new();
    /// <summary>信任代次和对应链角色资料以同一不可变状态发布，不保留已退休验证器的完整目录。</summary>
    private UaUserCertificateSessionState _state;
    /// <summary>已观察到撤权的激活不会因重新添加证书自动复活。</summary>
    private int _rejected;

    /// <summary>角色解析读取最近一次完整验证产生的资料，缓存必须绑定此对象身份。</summary>
    internal UaRoleSessionIdentity RoleIdentity => Volatile.Read(ref _state).Identity;

    /// <summary>只接受激活边界已成功验证的叶、策略、目录和角色证明。</summary>
    internal UaUserCertificateSessionIdentity(UaServer server, byte[] certificate, string policy,
        UaCertificateValidator validator, UaRoleSessionIdentity identity)
    {
        _server = server; _certificate = certificate.AsSpan().ToArray(); _policy = policy;
        _state = new(validator.Epoch, identity);
    }

    /// <summary>请求、副作用和后台采样共用撤权检查；错误只撤销本激活，不关闭其它会话的应用通道。</summary>
    internal uint Check()
    {
        if (Volatile.Read(ref _rejected) != 0) return UaStatusCodes.BadIdentityTokenRejected;
        if (ReferenceEquals(Volatile.Read(ref _state).Epoch, _server.UserCertificateValidator.Epoch)) return UaStatusCodes.Good;
        var rejected = false;
        lock (_gate)
        {
            if (_rejected != 0) return UaStatusCodes.BadIdentityTokenRejected;
            var validator = _server.UserCertificateValidator; var previous = _state;
            if (ReferenceEquals(previous.Epoch, validator.Epoch)) return UaStatusCodes.Good;
            using var certificate = X509CertificateLoader.LoadCertificate(_certificate);
            var identities = new List<UaRoleCertificateIdentity>();
            try
            {
                validator.ValidateUserCertificate(certificate, _policy,
                    proven => identities.Add(new(proven.Thumbprint, UaRoleSessionIdentity.Subject(proven))));
                var identity = previous.Identity;
                Volatile.Write(ref _state, new(validator.Epoch, new(identity.Endpoint, identity.TrustedApplication, identity.ApplicationUri, identities.ToArray())));
            }
            catch (UaException) { Volatile.Write(ref _rejected, 1); rejected = true; }
        }
        if (!rejected) return UaStatusCodes.Good;
        _server.Configuration?.RecordRejected(_certificate, userToken: true);
        return UaStatusCodes.BadIdentityTokenRejected;
    }
}

/// <summary>一次完整信任验证与其真实链角色依据，读取方不能混合两个信任代次。</summary>
internal sealed record UaUserCertificateSessionState(object Epoch, UaRoleSessionIdentity Identity);
