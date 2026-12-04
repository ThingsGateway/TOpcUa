using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一次HTTPS逻辑会话的独占认证代次，HTTP连接变化不会替换该对象。</summary>
internal sealed class UaHttpsSessionState
{
    /// <summary>所有业务服务固定此Token，客户端统一拥有并在退休时排空该传输。</summary>
    internal UaHttpsTransport Transport { get; }

    /// <summary>远端公开会话身份，与认证标识分别保存。</summary>
    internal UaNodeId SessionId { get; }

    /// <summary>原Session认证标识，不随并发后继会话变化。</summary>
    internal UaNodeId AuthenticationToken { get; }

    /// <summary>服务器实际修订的闲置期限，单位毫秒。</summary>
    internal double Timeout { get; }

    /// <summary>首次和显式重新激活的真实成功状态，保留GoodPasswordChangeRequired等细分类。</summary>
    internal uint ActivationStatus;

    /// <summary>原会话独占的最新应用挑战及用户临时公钥，只在客户端生命周期门内更新，退休后不能再签署身份。</summary>
    internal UaSessionRecovery Activation { get; }

    /// <summary>仅完整创建和激活后发布，接管已验证的独占证明快照，不保留生成响应中的共享数组。</summary>
    internal UaHttpsSessionState(UaHttpsTransport transport, CreateSessionResponse created, uint activationStatus, UaSessionRecovery activation)
    {
        Transport = transport;
        SessionId = created.SessionId;
        AuthenticationToken = created.AuthenticationToken;
        Timeout = created.RevisedSessionTimeout;
        ActivationStatus = activationStatus;
        Activation = activation;
    }
}
