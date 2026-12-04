using System;
using System.Collections.Generic;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 服务器拥有的逻辑会话；安全通道退出后保留至闲置期限，挑战和用户身份只能在会话锁内替换。
/// </summary>
internal sealed class UaServerSession
{
    /// <summary>
    /// 跨通道激活、业务提交与到期清理共享此锁，不取得其它连接的请求锁。
    /// </summary>
    internal object Gate { get; } = new();

    /// <summary>
    /// 不可预测的认证身份在迁移期间保持不变，退役后不得重新注册。
    /// </summary>
    internal UaNodeId AuthenticationToken { get; } = new(Guid.NewGuid(), 1);
    /// <summary>服务会话身份与认证令牌分别生成，跨通道恢复保持同一SessionId。</summary>
    internal UaNodeId SessionId { get; } = new(Guid.NewGuid(), 1);
    /// <summary>创建时固定的客户端应用名称，后续方法诊断直接借用，不由恢复请求覆写。</summary>
    internal string? ClientName { get; init; }
    /// <summary>创建期间安装的独立诊断状态，服务直接更新它，不为每次联系时间再次查会话目录。</summary>
    internal UaSessionDiagnostics? Diagnostics { get; set; }

    /// <summary>
    /// 当前绑定的物理连接；离线时为空，旧连接保留的引用不再授予业务访问。
    /// </summary>
    internal UaServerConnection? Connection { get; set; }

    /// <summary>HTTPS绑定监听入口而非池中的HTTP连接，Session不持有任何单次请求或响应流。</summary>
    internal UaHttpsServerTransport? HttpsTransport { get; set; }

    /// <summary>mTLS创建时固定的客户端叶；每个HTTP业务都与宿主实际TLS证书按字节绑定。</summary>
    internal byte[]? HttpsClientLeaf { get; init; }

    /// <summary>mTLS创建时的应用身份代次，在线轮换后原会话不能继续使用旧应用证明。</summary>
    internal object? HttpsIdentityEpoch { get; init; }

    /// <summary>mTLS完整应用链最近通过的不可变信任快照，更新后先重新验证再继续业务。</summary>
    internal UaCertificateValidator? HttpsValidatedTrust { get; set; }

    /// <summary>创建时固定的真实传输映射，恢复不能把TLS会话迁移为无保护TCP会话。</summary>
    internal string TransportProfileUri { get; init; } = UaEndpointSelector.TcpBinaryTransportProfile;

    /// <summary>
    /// 最近一次完整身份验证是否成功，未激活会话不得迁移到其它通道。
    /// </summary>
    internal bool Activated { get; set; }

    /// <summary>
    /// 关闭或到期后终止会话，重复清理不重复释放挑战与订阅。
    /// </summary>
    internal bool Retired { get; private set; }

    /// <summary>
    /// 创建时固定的应用 URI，与客户端证书身份共同约束恢复来源。
    /// </summary>
    internal string? ApplicationUri { get; init; }

    /// <summary>
    /// 最近一次成功激活的稳定用户身份，不保存密码或用户签名。
    /// </summary>
    internal UaSubscriptionOwner Owner { get; set; }

    /// <summary>
    /// 当前授权代次在重新激活时退休，旧在途操作不能借用新通道的权限。
    /// </summary>
    internal UaAuthorizationContext? Authorization { get; set; }

    /// <summary>
    /// 用户证书的 UTC 到期时间，匿名与用户名不增加额外凭据期限。
    /// </summary>
    internal DateTime CredentialsExpiryUtc { get; set; } = DateTime.MaxValue;

    /// <summary>
    /// 最后一次有效服务或激活的单调时间戳，连接重建本身不刷新期限。
    /// </summary>
    internal long LastActivity { get; set; }

    /// <summary>
    /// CreateSession 协商的闲置期限，单位毫秒。
    /// </summary>
    internal double Timeout { get; init; }

    /// <summary>
    /// 创建时的响应正文上限；恢复后的连接只能进一步收紧此上限。
    /// </summary>
    internal int MaximumResponseLength { get; init; }

    /// <summary>创建或迁移时一次计算的当前通道响应预算，请求直接捕获该不可变对象。</summary>
    internal UaEncodingLimits ResponseLimits { get; set; } = UaEncodingLimits.Default;

    /// <summary>
    /// 原始通道的安全模式，跨通道激活必须保持同等保护。
    /// </summary>
    internal MessageSecurityMode SecurityMode { get; init; }

    /// <summary>
    /// 原始通道的密码策略，不能通过恢复将会话降到另一策略。
    /// </summary>
    internal string SecurityPolicyUri { get; init; } = UaSecurityPolicies.None;

    /// <summary>
    /// 最近交付的独占服务器挑战，成功激活后清零并替换。
    /// </summary>
    internal byte[]? ServerNonce { get; set; }

    /// <summary>
    /// CreateSession 的独占客户端挑战，增强会话证明在恢复时继续使用。
    /// </summary>
    internal byte[]? ClientNonce { get; init; }

    /// <summary>
    /// 原始客户端公共证书链，用叶证书核对恢复来源，增强证明保留精确创建字节。
    /// </summary>
    internal byte[]? ClientCertificate { get; init; }

    /// <summary>
    /// 创建响应中的服务器公共证书链，后续应用和用户签名使用同一输入。
    /// </summary>
    internal byte[]? ServerCertificate { get; init; }

    /// <summary>
    /// 用户名密码的会话独占临时密钥，仅成功消费后替换；字段用于密码计划的引用更新。
    /// </summary>
    internal UaEphemeralSessionKey? UserSessionKey;

    /// <summary>
    /// 浏览续点归逻辑会话所有，物理连接释放不销毁其独占结果。
    /// </summary>
    internal Dictionary<Guid, UaBrowseContinuation> Continuations { get; } = new();

    /// <summary>
    /// 历史游标按需创建，由会话关闭或重新认证统一释放。
    /// </summary>
    internal UaHistorySession? History { get; set; }

    /// <summary>
    /// 文件句柄按需登记在逻辑会话，断线恢复保留；退役发起取消，挂载负责异步排空真实流。
    /// </summary>
    internal HashSet<UaOpenFile>? OpenFiles { get; set; }

    /// <summary>
    /// 单调期限包含精确到期边界，UTC 时钟调整不延长会话。
    /// </summary>
    internal bool IsExpired(TimeProvider clock) => clock.GetElapsedTime(LastActivity).TotalMilliseconds >= Timeout;

    /// <summary>
    /// 会话锁内结束认证并归还资源；断开物理连接不调用此方法。
    /// </summary>
    internal void Retire(UaServer server, bool deleteSubscriptions)
    {
        if (Retired) return;
        Retired = true;
        Connection = null;
        HttpsTransport = null;
        Authorization?.Retire();
        Authorization = null;
        server.ClearSubscriptionSession(AuthenticationToken, deleteSubscriptions);
        Continuations.Clear();
        History?.Dispose();
        History = null;
        if (OpenFiles != null)
            foreach (var file in OpenFiles) _ = file.Retire();
        if (ServerNonce != null) CryptographicOperations.ZeroMemory(ServerNonce);
        if (ClientNonce != null) CryptographicOperations.ZeroMemory(ClientNonce);
        ServerNonce = null;
        UserSessionKey?.Dispose();
        UserSessionKey = null;
    }
}
