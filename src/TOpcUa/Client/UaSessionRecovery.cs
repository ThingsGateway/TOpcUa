using System;
using System.Security.Cryptography;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 逻辑会话的独占恢复快照，不保存用户密码或私钥；成功恢复后应从新客户端取得最新挑战快照。
/// </summary>
public sealed class UaSessionRecovery : IDisposable
{
    /// <summary>
    /// 复制与释放共享短锁，恢复操作只借用自己的副本，不跨网络等待持有此锁。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 释放后的快照不能再导出认证身份和挑战。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 创建时服务器返回的稳定会话身份，通道迁移不重新创建逻辑会话。
    /// </summary>
    public UaNodeId SessionId { get; }

    /// <summary>
    /// 恢复目标必须具有同一受信服务器和端点身份，不能把认证发送给其它地址。
    /// </summary>
    internal Uri Endpoint { get; }

    /// <summary>
    /// 原客户端的应用身份，恢复客户端必须继续使用同一应用 URI。
    /// </summary>
    internal string ApplicationUri { get; }

    /// <summary>
    /// 原通道保护模式，恢复不能隐式降级。
    /// </summary>
    internal MessageSecurityMode SecurityMode { get; }

    /// <summary>
    /// 原通道使用的生成密码计划身份。
    /// </summary>
    internal string SecurityPolicyUri { get; }

    /// <summary>
    /// 原始客户端挑战的独占副本，增强会话证明仍引用创建时的精确输入。
    /// </summary>
    internal byte[]? ClientNonce { get; }

    /// <summary>
    /// 原创建请求的客户端公共链，不包含私钥。
    /// </summary>
    internal byte[]? ClientCertificate { get; }

    /// <summary>
    /// 仅保留激活所需的服务器证书、最新挑战、用户密钥响应和认证 Token，不保留整个发现目录。
    /// </summary>
    internal CreateSessionResponse Metadata { get; }

    /// <summary>
    /// 原会话实际选择的身份策略，恢复不会重新选择其它策略或身份类型。
    /// </summary>
    internal UserTokenPolicy TokenPolicy { get; }

    /// <summary>
    /// 从已经认证的创建结果固定精确输入，所有数组和协议身份独立于响应缓冲。
    /// </summary>
    internal UaSessionRecovery(CreateSessionResponse created, byte[]? clientNonce, byte[]? clientCertificate,
        UserTokenPolicy token, Uri endpoint, string applicationUri, MessageSecurityMode mode, string policyUri)
    {
        SessionId = created.SessionId;
        Endpoint = endpoint;
        ApplicationUri = applicationUri;
        SecurityMode = mode;
        SecurityPolicyUri = policyUri;
        ClientNonce = clientNonce?.AsSpan().ToArray();
        ClientCertificate = clientCertificate?.AsSpan().ToArray();
        Metadata = new CreateSessionResponse
        {
            SessionId = created.SessionId,
            AuthenticationToken = created.AuthenticationToken,
            RevisedSessionTimeout = created.RevisedSessionTimeout,
            MaxRequestMessageSize = created.MaxRequestMessageSize,
            ServerCertificate = created.ServerCertificate?.AsSpan().ToArray(),
            ServerNonce = created.ServerNonce?.AsSpan().ToArray(),
            ResponseHeader = new ResponseHeader { AdditionalHeader = CloneExtension(created.ResponseHeader?.AdditionalHeader ?? default) }
        };
        TokenPolicy = new UserTokenPolicy
        {
            PolicyId = token.PolicyId,
            TokenType = token.TokenType,
            SecurityPolicyUri = token.SecurityPolicyUri,
            IssuedTokenType = token.IssuedTokenType,
            IssuerEndpointUrl = token.IssuerEndpointUrl
        };
    }

    /// <summary>
    /// 调用方和客户端分别拥有自己的快照，释放一方不能破坏另一方正在进行的恢复。
    /// </summary>
    internal UaSessionRecovery Clone()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new UaSessionRecovery(Metadata, ClientNonce, ClientCertificate, TokenPolicy, Endpoint, ApplicationUri,
                SecurityMode, SecurityPolicyUri);
        }
    }

    /// <summary>
    /// 成功激活后用最新服务器挑战和用户临时公钥取代已消费的输入，旧挑战立即清零。
    /// </summary>
    internal void Update(ActivateSessionResponse activated)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Metadata.ServerNonce != null) CryptographicOperations.ZeroMemory(Metadata.ServerNonce);
            Metadata.ServerNonce = activated.ServerNonce?.AsSpan().ToArray();
            Metadata.ResponseHeader.AdditionalHeader = CloneExtension(activated.ResponseHeader?.AdditionalHeader ?? default);
        }
    }

    /// <summary>
    /// 公钥扩展正文属于当前恢复快照，不能借用源响应或上一次调用的数组。
    /// </summary>
    private static UaExtensionObject CloneExtension(UaExtensionObject value)
        => new(value.EncodingId, value.Encoding, value.Body?.AsSpan().ToArray());

    /// <summary>
    /// 结束恢复凭据的本地生命周期，清除挑战并禁止后继复制；公共证书不作为秘密擦除。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (ClientNonce != null) CryptographicOperations.ZeroMemory(ClientNonce);
            if (Metadata.ServerNonce != null) CryptographicOperations.ZeroMemory(Metadata.ServerNonce);
            Metadata.AuthenticationToken = default;
        }
    }
}
