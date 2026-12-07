using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

using TUtility;

using TouchSocket.Core;
using TouchSocket.Sockets;

namespace TGateway.OpcUa;

/// <summary>
/// 独立 Foundation UA 客户端，服务请求通过静态编解码器及通道等待池关联。
/// </summary>
public sealed class UaClient : UaTcpDevice, IUaServiceTransport, IUaSessionSource
{
    /// <summary>
    /// 握手接收验证使用生成模型的标准编码身份，不在调用链散落数值标识。
    /// </summary>
    private static readonly uint OpenRequestEncodingId = new OpenSecureChannelRequest().BinaryEncodingId;

    /// <summary>
    /// 串行连接建立与 Session 激活，避免交叉使用认证状态。
    /// </summary>
    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    /// <summary>
    /// 仅使用反向接纳时创建，客户端释放会中止尚未交接的等待，普通拨号不分配此资源。
    /// </summary>
    private CancellationTokenSource? _reverseConnectCancellation;

    /// <summary>
    /// 串行提交分块，确保在线序号与发送顺序一致。
    /// </summary>
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>
    /// 同一连接只允许一个 OPN 挑战在途，直接生成服务调用也遵守此门。
    /// </summary>
    private readonly SemaphoreSlim _openGate = new(1, 1);

    /// <summary>
    /// 并行业务共享一次按需续期，不因同一到期时刻重复发起握手。
    /// </summary>
    private readonly SemaphoreSlim _renewGate = new(1, 1);

    /// <summary>
    /// 完整 uint 线编号与 Foundation int 等待签名分别保存，槽位在请求结束后复用。
    /// </summary>
    private readonly Dictionary<uint, int> _pending = new();

    /// <summary>只保护请求编号和签名索引，锁内不编码、发送或唤醒等待者。</summary>
    private readonly object _pendingGate = new();

    /// <summary>
    /// 当前物理连接独占的 UASC 状态。
    /// </summary>
    private readonly UaSecureConversation _secure = new(UaEncodingLimits.Default.MaxMessageLength);

    /// <summary>
    /// 线请求编号即使超过 int.MaxValue 也不直接作为等待池签名。
    /// </summary>
    private int _requestCounter;

    /// <summary>
    /// HEL/ACK 不带请求编号，连接门内保存其独立等待签名。
    /// </summary>
    private int _helloSign = -1;

    /// <summary>
    /// ACK 中服务器实际承诺的发送上限，按连接独占并在分块处理前校验。
    /// </summary>
    private int _receiveChunkLength = DefaultMaximumChunkLength;

    /// <summary>
    /// 在取消等待前保存远端关闭或协议故障，避免丢失真实原因。
    /// </summary>
    private Exception? _transportFault;

    /// <summary>并行服务响应只复用生成器标记的短端点元数据，槽位及最大文本长度固定。</summary>
    private readonly UaMetadataTextCache _metadataTexts = new();

    /// <summary>并发响应共享有界短节点身份，字符串独立于接收缓冲且释放后不再进入缓存。</summary>
    private readonly UaNodeIdTextCache _nodeIdTexts = new(concurrent: true);

    /// <summary>
    /// 本实例创建的 Foundation 配置与通道，在异步释放中回收。
    /// </summary>
    private ChannelOptions? _options;

    /// <summary>外部承载保存原连接策略供显式重连使用，核心不依赖具体 WebSocket 库。</summary>
    private Func<UaClient, Uri, CancellationToken, ValueTask>? _reconnectTransport;

    /// <summary>
    /// 本地证书和完整公共链的独占快照，关闭不影响配置方句柄。
    /// </summary>
    private UaApplicationIdentity? _identity;

    /// <summary>
    /// 连接前已受信的服务器完整身份，OPN 和 Session 都绑定其叶证书。
    /// </summary>
    private UaCertificateChain? _serverIdentity;

    /// <summary>
    /// 当前在途 OPN 的请求编号，只在接收回调内安装对应响应的密钥。
    /// </summary>
    private uint _openingRequestId;

    /// <summary>
    /// 当前 OPN 实际发送的客户端挑战快照，握手收尾时清除。
    /// </summary>
    private byte[]? _openingNonce;

    /// <summary>
    /// OPN 请求发送前的单调起点，不能以服务器 UTC 时间延长本地期限。
    /// </summary>
    private long _openingTimestamp;

    /// <summary>
    /// 上轮通道服务器挑战，用于拒绝续期重用。
    /// </summary>
    private byte[]? _channelServerNonce;

    /// <summary>
    /// 一次会话创建发布一个不可变认证代次，迟到请求只能撤销自己捕获的那一代。
    /// </summary>
    private UaClientSession? _session;
    /// <summary>当前会话最近成功激活的标准状态，保留GoodPasswordChangeRequired等成功细分类。</summary>
    private uint _sessionActivationStatus = UaStatusCodes.BadSessionNotActivated;

    /// <summary>
    /// 最近成功激活的恢复输入独立于当前通道，断线保留，显式关闭、到期或客户端释放时清除。
    /// </summary>
    private UaSessionRecovery? _recovery;

    /// <summary>
    /// 仅串行会话代次转换及其模型失效通知，普通请求仍无锁读取不可变会话。
    /// </summary>
    private readonly object _sessionGate = new();

    /// <summary>
    /// 释放开始后禁止在途创建响应重新发布认证；仅在会话冷锁内访问。
    /// </summary>
    private bool _sessionDisposed;

    /// <summary>
    /// 会话发布、当前代次退役和通道退场时使关联模型目录同步失效，不向外部开放任意回调。
    /// </summary>
    internal event Action? SessionContextChanged;

    /// <summary>内建会话消费者共用原失效通知，不增加面向宿主的任意回调入口。</summary>
    event Action? IUaSessionSource.SessionContextChanged
    {
        add => SessionContextChanged += value;
        remove => SessionContextChanged -= value;
    }

    /// <summary>
    /// 显式安全选择；空值建立 None，安全配置失败不会降级。
    /// </summary>
    public UaClientSecurityOptions? Security { get; init; }

    /// <summary>
    /// 可选用户名身份，空值沿用匿名；只有显式验证服务器证书的安全连接才可发送凭据。
    /// </summary>
    public UaUserNameIdentity? UserIdentity { get; init; }

    /// <summary>
    /// 显式用户证书和私钥，与用户名身份互斥；调用方在会话建立完成前保持其可用。
    /// </summary>
    public UaUserCertificateIdentity? CertificateIdentity { get; init; }

    /// <summary>
    /// 本地证书与 Token 期限的时间来源，便于宿主统一管理和单调到期判断。
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// 已建立的 UA TCP 端点。
    /// </summary>
    public Uri? Endpoint { get; private set; }

    /// <summary>
    /// Session 激活后用于后续服务的认证标识。
    /// </summary>
    public UaNodeId AuthenticationToken => Volatile.Read(ref _session)?.AuthenticationToken ?? default;
    /// <summary>可观察标准首次改密提示；没有成功激活的会话返回BadSessionNotActivated。</summary>
    public uint SessionActivationStatus => Volatile.Read(ref _sessionActivationStatus);

    /// <summary>
    /// 服务等待期限，单位毫秒，连接握手使用相同预算。
    /// </summary>
    public int OperationTimeout { get; init; } = 10000;

    /// <summary>
    /// 客户端应用 URI，同时用于服务器会话描述。
    /// </summary>
    public string ApplicationUri { get; init; } = "urn:TGateway.OpcUa:Client";

    /// <summary>
    /// 客户端使用 Foundation TCP 主动连接通道。
    /// </summary>
    public override ChannelTypeEnum[] SupportedChannelTypes()
    {
        return new[] { ChannelTypeEnum.TcpClient };
    }

    /// <summary>
    /// 先验证显式身份再建立所选策略通道，尚不创建 Session，便于发现服务使用。
    /// </summary>
    public async ValueTask ConnectAsync(string endpointUrl, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        if (endpoint.Scheme != "opc.tcp" || endpoint.Port < 1)
            throw new ArgumentException("Expected an opc.tcp endpoint with a port.", nameof(endpointUrl));
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Channel != null)
                throw new InvalidOperationException("This client already owns a transport; create a new client for another connection.");
            ConfigureConnectionSecurity(endpoint);
            _options = new ChannelOptions
            {
                ChannelType = ChannelTypeEnum.TcpClient,
                RemoteUrl = $"tcp://{endpoint.Host}:{endpoint.Port}",
                ConnectTimeout = OperationTimeout
            };
            var channel = (TcpClientChannel)await CreateChannelAsync(_options.Config, _options).ConfigureAwait(false);
            InitChannel(new ChannelObject(channel));
            await channel.SetupAsync(_options.Config).ConfigureAwait(false);
            Endpoint = endpoint;
            await channel.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await EstablishChannelAsync(channel, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (Channel != null)
                await Channel.CloseAsync("UA connection establishment failed.", CancellationToken.None).ConfigureAwait(false);
            _identity?.Dispose();
            _identity = null;
            _serverIdentity?.Dispose();
            _serverIdentity = null;
            throw;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    /// <summary>
    /// 在已启动的反向监听器登记精确服务器身份，接纳后复用正常HEL/OPN；不会主动连接业务端点。
    /// </summary>
    public async ValueTask ConnectReverseAsync(UaReverseConnectListener listener, string endpointUrl, string serverApplicationUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverApplicationUri);
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        if (endpoint.Scheme is "wss" or "opc.wss") endpoint = UaWebSocketProfiles.ParseEndpoint(endpointUrl);
        UaReverseHelloMessage.Validate(serverApplicationUri, endpoint.AbsoluteUri);
        if (Security != null && Security.ServerApplicationUri != serverApplicationUri)
            throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The reverse server URI does not match the configured security identity.");
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Channel != null)
                throw new InvalidOperationException("This client already owns a transport; create a new client for another connection.");
            CancellationToken lifetime;
            lock (_sessionGate)
            {
                ObjectDisposedException.ThrowIf(_sessionDisposed, this);
                lifetime = (_reverseConnectCancellation ??= new CancellationTokenSource()).Token;
            }
            ConfigureConnectionSecurity(endpoint);
            Endpoint = endpoint;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
            budget.CancelAfter(OperationTimeout);
            try
            {
                var channel = await listener.WaitAsync(this, serverApplicationUri, endpoint, budget.Token).ConfigureAwait(false);
                await EstablishChannelAsync(channel, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                throw new UaException(UaStatusCodes.BadTimeout, "The reverse connection establishment deadline expired.");
            }
        }
        catch
        {
            if (Channel != null)
                await Channel.CloseAsync("UA reverse connection establishment failed.", CancellationToken.None).ConfigureAwait(false);
            _identity?.Dispose();
            _identity = null;
            _serverIdentity?.Dispose();
            _serverIdentity = null;
            throw;
        }
        finally { _connectionGate.Release(); }
    }

    /// <summary>
    /// 接收回调先完成所有权交接再唤醒握手任务，后继帧直接进入本客户端的原有接收状态机。
    /// </summary>
    internal void AttachReverseChannel(IClientChannel channel)
    {
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed, this);
            if (Channel != null) throw new InvalidOperationException("The reverse client already owns a transport.");
            InitChannel(new ChannelObject(channel));
        }
    }

    /// <summary>
    /// 监听器先收到已交接帧时直接交付本状态机，故障仍先记录在客户端再由监听器关闭底层通道。
    /// </summary>
    internal async ValueTask ReceiveReverseFrameAsync(IClientChannel channel, UaTcpMessage message)
    {
        try
        {
            if (message.Exception != null) throw message.Exception;
            await OnFrameAsync(channel, message).ConfigureAwait(false);
        }
        catch (Exception exception) { OnTransportFault(exception); throw; }
    }

    /// <summary>由真实 WebSocket 通道交接唯一所有权，复用原 HEL/OPN、服务等待与会话状态机。</summary>
    internal async ValueTask ConnectWebSocketAsync(Uri endpoint, IClientChannel channel,
        Func<UaClient, Uri, CancellationToken, ValueTask> reconnectTransport, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed, this);
            if (Channel != null) throw new InvalidOperationException("This client already owns a transport.");
            ConfigureConnectionSecurity(endpoint);
            InitChannel(new ChannelObject(channel));
            Endpoint = endpoint;
            await channel.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await EstablishChannelAsync(channel, cancellationToken).ConfigureAwait(false);
            _reconnectTransport = reconnectTransport;
        }
        catch
        {
            await channel.CloseAsync("UA WebSocket establishment failed.", CancellationToken.None).ConfigureAwait(false);
            _identity?.Dispose();
            _identity = null;
            _serverIdentity?.Dispose();
            _serverIdentity = null;
            throw;
        }
        finally { _connectionGate.Release(); }
    }

    /// <summary>真实外部承载关闭后退役本客户端认证代次，不通过虚假的 TCP 事件模拟断线。</summary>
    internal ValueTask<bool> ExternalChannelStoppedAsync(IClientChannel channel) => ChannelStopped(channel, true);

    /// <summary>
    /// 普通拨号和反向接纳使用相同的显式证书信任、端点主机及生成密码计划。
    /// </summary>
    private void ConfigureConnectionSecurity(Uri endpoint)
    {
        if (Security == null) return;
        ArgumentNullException.ThrowIfNull(Security.CertificateValidator);
        var policy = UaSecurityPolicy.Resolve(Security.SecurityPolicyUri);
        _identity = new UaApplicationIdentity(Security.SecurityMode, Security.ApplicationCertificate,
            Security.ApplicationCertificateChain, ApplicationUri, null, TimeProvider, policy);
        _serverIdentity = UaCertificateChain.Read(Security.ServerCertificate);
        Security.CertificateValidator.ValidateChain(_serverIdentity.Encoded, Security.ServerApplicationUri, endpoint.Host, policy.Uri);
        var protection = policy.CreateProtection(Security.SecurityMode, _identity.Certificate,
            _serverIdentity.Certificate, _identity.Encoded, _serverIdentity.Encoded);
        try { _secure.ConfigureProtection(protection); }
        catch { protection.Dispose(); throw; }
    }

    /// <summary>
    /// 安全通道方向与TCP发起方无关，统一发送客户端HEL及首次OPN。
    /// </summary>
    private async ValueTask EstablishChannelAsync(IClientChannel channel, CancellationToken cancellationToken)
    {
        await ExchangeHelloAsync(channel, cancellationToken).ConfigureAwait(false);
        await this.OpenSecureChannelAsync(new OpenSecureChannelRequest
        {
            RequestHeader = new RequestHeader(), RequestType = SecurityTokenRequestType.Issue,
            SecurityMode = Security?.SecurityMode ?? MessageSecurityMode.None, RequestedLifetime = 600000
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 显式续期当前策略并保留有时限的旧 Token；普通业务也会在四分之三期限后按需调用。
    /// </summary>
    public async ValueTask RenewSecureChannelAsync(CancellationToken cancellationToken = default)
    {
        await RenewChannelAsync(false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 合并并行到期请求，完整提交后的取消会结束不确定的握手，不能继续使用未知代次。
    /// </summary>
    private async ValueTask RenewChannelAsync(bool onlyIfRequired, CancellationToken cancellationToken)
    {
        await _renewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (onlyIfRequired && !_secure.RenewalRequired)
                return;
            if (_secure.ChannelId == 0)
                throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA secure channel is not open.");
            await this.OpenSecureChannelAsync(new OpenSecureChannelRequest
            {
                RequestType = SecurityTokenRequestType.Renew,
                SecurityMode = Security?.SecurityMode ?? MessageSecurityMode.None,
                ClientNonce = null,
                RequestedLifetime = 600000
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _renewGate.Release();
        }
    }

    /// <summary>
    /// 交换传输配额，ACK 从 Foundation 等待池取回，不建立第二套等待对象。
    /// </summary>
    private async ValueTask ExchangeHelloAsync(IClientChannel channel, CancellationToken cancellationToken)
    {
        using var wait = channel.WaitHandlePool.GetWaitDataAsync(out var sign, OperationTimeout);
        _helloSign = sign;
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer);
            writer.WriteUInt32(0);
            writer.WriteUInt32((uint)MaximumChunkLength);
            writer.WriteUInt32((uint)MaximumChunkLength);
            writer.WriteUInt32((uint)UaEncodingLimits.Default.MaxMessageLength);
            writer.WriteUInt32(1024);
            writer.WriteString(Endpoint!.AbsoluteUri);
            var bytes = new byte[8 + buffer.WrittenCount];
            new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', bytes.Length).Write(bytes);
            buffer.WrittenSpan.CopyTo(bytes.AsSpan(8));
            await SendFrameAsync(channel, bytes, cancellationToken).ConfigureAwait(false);
            await wait.WaitAsync(cancellationToken, channel.ClosedToken).ConfigureAwait(false);
            if (wait.TakeCompletedData() == null)
                throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA HEL was not acknowledged.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UaException(_transportFault is UaException protocol ? protocol.StatusCode : UaStatusCodes.BadSecureChannelClosed,
                _transportFault?.Message ?? "UA transport closed while waiting for an acknowledgement.", _transportFault);
        }
        finally
        {
            _helloSign = -1;
        }
    }

    /// <summary>
    /// 在发现和创建响应中使用统一密码目录核对身份令牌，避免临时协商策略遗漏或与通道计划混用。
    /// </summary>
    private UserTokenPolicy SelectSessionToken(EndpointDescription[]? endpoints, UserTokenType requestedType)
    {
        UserTokenPolicy? selected = null;
        var offered = false;
        foreach (var endpoint in endpoints ?? Array.Empty<EndpointDescription>())
        {
            if (endpoint.SecurityMode != (Security?.SecurityMode ?? MessageSecurityMode.None)
                || endpoint.SecurityPolicyUri != (_identity?.Policy.Uri ?? UaSecurityPolicies.None))
                continue;
            if (Security != null)
            {
                if (endpoint.Server?.ApplicationUri != Security.ServerApplicationUri)
                    throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The session endpoint does not identify the selected server application.");
                using var advertised = UaCertificateChain.Read(endpoint.ServerCertificate);
                if (!advertised.Certificate.RawDataMemory.Span.SequenceEqual(_serverIdentity!.Certificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The session endpoint certificate does not identify the selected server.");
            }
            foreach (var token in endpoint.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>())
            {
                if (token == null || token.TokenType != requestedType || string.IsNullOrEmpty(token.PolicyId))
                    continue;
                offered = true;
                if (!UaEndpointSelector.IsUsableToken(endpoint, token, requestedType))
                    continue;
                selected ??= token;
            }
        }
        return selected ?? throw new UaException(offered ? UaStatusCodes.BadSecurityPolicyRejected : UaStatusCodes.BadIdentityTokenInvalid,
            "Server does not offer a usable policy for the requested identity on this endpoint.");
    }

    /// <summary>
    /// 按显式身份和匹配端点公布的策略建立会话；密码或证书证明绑定受信服务器及本次会话挑战。
    /// </summary>
    public async ValueTask OpenSessionAsync(CancellationToken cancellationToken = default)
    {
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var establishing = false;
        UaClientSession? session = null;
        byte[]? clientNonce = null;
        try
        {
            if (Channel is not IClientChannel { Online: true } || Endpoint == null || _secure.ChannelId == 0)
                throw new InvalidOperationException("UA secure channel is not open.");
            if (!AuthenticationToken.IsNull)
                throw new InvalidOperationException("UA session is already active.");
            if (UserIdentity != null && CertificateIdentity != null)
                throw new InvalidOperationException("A session must select one explicit user identity.");
            if ((UserIdentity != null || CertificateIdentity != null) && Security == null)
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An explicit user identity requires a trusted secure channel.");
            establishing = true;
            var userPolicyUri = _identity?.Policy.Uri;
            if (UserIdentity != null)
            {
                var endpoints = await this.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Endpoint.AbsoluteUri }, cancellationToken).ConfigureAwait(false);
                var offered = SelectSessionToken(endpoints.Endpoints, UserTokenType.UserName);
                userPolicyUri = string.IsNullOrEmpty(offered.SecurityPolicyUri) ? _identity!.Policy.Uri : offered.SecurityPolicyUri;
            }
            clientNonce = RandomNumberGenerator.GetBytes(_identity?.Policy.SessionNonceLength ?? UaBasic256Sha256Parameters.SessionNonceLength);
            var created = await this.CreateSessionAsync(new CreateSessionRequest
            {
                RequestHeader = new RequestHeader { AdditionalHeader = UserIdentity != null && userPolicyUri != UaSecurityPolicies.None
                    ? UaSecurityPolicy.Resolve(userPolicyUri).UserNameKeyRequest : default },
                ClientDescription = new ApplicationDescription
                {
                    ApplicationUri = ApplicationUri,
                    ProductUri = "urn:TGateway.OpcUa",
                    ApplicationName = new UaLocalizedText("TGateway.OpcUa"),
                    ApplicationType = ApplicationType.Client
                },
                EndpointUrl = Endpoint.AbsoluteUri,
                SessionName = ApplicationUri,
                ClientNonce = clientNonce,
                ClientCertificate = _identity?.Encoded.AsSpan().ToArray(),
                RequestedSessionTimeout = 60000,
                MaxResponseMessageSize = (uint)UaEncodingLimits.Default.MaxMessageLength
            }, cancellationToken).ConfigureAwait(false);
            if (Security != null)
            {
                _identity!.Policy.ValidateSessionNonce(created.ServerNonce, _channelServerNonce);
                using var presented = UaCertificateChain.Read(created.ServerCertificate);
                if (!presented.Certificate.RawDataMemory.Span.SequenceEqual(_serverIdentity!.Certificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The session server certificate does not identify the selected secure channel peer.");
                var proof = UaSessionSignatureData.Create(_identity.Policy, true, false, _secure.ChannelThumbprint,
                    _identity.Encoded, created.ServerCertificate, clientNonce, created.ServerNonce);
                _identity.Policy.VerifyApplication(_serverIdentity.Certificate, created.ServerSignature, proof.Prefix.Span, proof.Nonce.Span);
            }
            if (created.SessionId.IsNull || created.AuthenticationToken.IsNull)
                throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The session response does not contain valid session and authentication identifiers.");
            session = new UaClientSession(created.AuthenticationToken);
            PublishSession(session);
            var requestedTokenType = CertificateIdentity != null ? UserTokenType.Certificate
                : UserIdentity != null ? UserTokenType.UserName : UserTokenType.Anonymous;
            var selectedToken = SelectSessionToken(created.ServerEndpoints, requestedTokenType);
            if (UserIdentity != null && (string.IsNullOrEmpty(selectedToken.SecurityPolicyUri) ? _identity!.Policy.Uri : selectedToken.SecurityPolicyUri) != userPolicyUri)
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The session username policy differs from the authenticated endpoint selection.");
            using var recovery = new UaSessionRecovery(created, clientNonce, _identity?.Encoded.AsSpan().ToArray(), selectedToken,
                Endpoint, ApplicationUri, Security?.SecurityMode ?? MessageSecurityMode.None, _identity?.Policy.Uri ?? UaSecurityPolicies.None);
            var activated = await ActivateIdentityAsync(recovery, cancellationToken).ConfigureAwait(false);
            recovery.Update(activated);
            InstallRecovery(session, recovery);
        }
        catch when (establishing)
        {
            RetireSession(session);
            if (Security != null && Channel is IClientChannel channel)
            {
                try
                {
                    channel.WaitHandlePool.CancelAll();
                    await CloseTransportAsync(channel, "UA secure session establishment failed.").ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            throw;
        }
        finally
        {
            if (clientNonce != null) CryptographicOperations.ZeroMemory(clientNonce);
            _connectionGate.Release();
        }
    }

    /// <summary>
    /// 导出独占的最新恢复输入，连接中断后仍可调用；调用方负责释放，不包含账户密码或私钥。
    /// </summary>
    public UaSessionRecovery CaptureSessionRecovery()
    {
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed, this);
            return _recovery?.Clone() ?? throw new InvalidOperationException("No activated session is available for recovery.");
        }
    }

    /// <summary>
    /// 在已建立的新通道上重新激活原会话；失败不创建替代会话，不自动重放任何业务操作。
    /// </summary>
    public async ValueTask RecoverSessionAsync(UaSessionRecovery recovery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        using var owned = recovery.Clone();
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        UaClientSession? session = null;
        try
        {
            if (Channel is not IClientChannel { Online: true } || Endpoint == null || _secure.ChannelId == 0 || !AuthenticationToken.IsNull)
                throw new InvalidOperationException("Recovery requires a connected channel without an active session.");
            if (Endpoint != owned.Endpoint || ApplicationUri != owned.ApplicationUri
                || (Security?.SecurityMode ?? MessageSecurityMode.None) != owned.SecurityMode
                || (_identity?.Policy.Uri ?? UaSecurityPolicies.None) != owned.SecurityPolicyUri)
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The recovery target does not match the original endpoint and application security.");
            var tokenType = CertificateIdentity != null ? UserTokenType.Certificate : UserIdentity != null ? UserTokenType.UserName : UserTokenType.Anonymous;
            if (UserIdentity != null && CertificateIdentity != null || tokenType != owned.TokenPolicy.TokenType)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "Recovery requires the original user identity type.");
            if (Security != null)
            {
                using var originalClient = UaCertificateChain.Read(owned.ClientCertificate);
                using var originalServer = UaCertificateChain.Read(owned.Metadata.ServerCertificate);
                if (!originalClient.Certificate.RawDataMemory.Span.SequenceEqual(_identity!.Certificate.RawDataMemory.Span)
                    || !originalServer.Certificate.RawDataMemory.Span.SequenceEqual(_serverIdentity!.Certificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The recovery channel certificates do not identify the original applications.");
            }
            session = new UaClientSession(owned.Metadata.AuthenticationToken);
            PublishSession(session);
            var activated = await ActivateIdentityAsync(owned, cancellationToken).ConfigureAwait(false);
            owned.Update(activated);
            InstallRecovery(session, owned);
        }
        catch
        {
            if (session != null) RetireSession(session);
            throw;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    /// <summary>
    /// 显式创建同配置的新客户端并恢复会话，成功后由调用方释放旧客户端；失败释放本次新通道。
    /// </summary>
    public async ValueTask<UaClient> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        using var recovery = CaptureSessionRecovery();
        var client = new UaClient { ApplicationUri = ApplicationUri, Security = Security, UserIdentity = UserIdentity,
            CertificateIdentity = CertificateIdentity, OperationTimeout = OperationTimeout, TimeProvider = TimeProvider };
        try
        {
            if (_reconnectTransport is { } connect)
                await connect(client, recovery.Endpoint, cancellationToken).ConfigureAwait(false);
            else await client.ConnectAsync(recovery.Endpoint.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            await client.RecoverSessionAsync(recovery, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 初次激活和恢复共用同一生成请求、应用证明及用户证明，成功响应还必须提供全新的服务器挑战。
    /// </summary>
    private async ValueTask<ActivateSessionResponse> ActivateIdentityAsync(UaSessionRecovery recovery, CancellationToken cancellationToken)
    {
        var created = recovery.Metadata;
        var selectedToken = recovery.TokenPolicy;
        var clientSignature = new SignatureData();
        if (Security != null)
        {
            var proof = UaSessionSignatureData.Create(_identity!.Policy, false, false, _secure.ChannelThumbprint,
                recovery.ClientCertificate, created.ServerCertificate, recovery.ClientNonce, created.ServerNonce);
            clientSignature = _identity.Policy.SignApplication(_identity.Certificate, proof.Prefix.Span, proof.Nonce.Span);
        }
        UserNameIdentityToken? userToken = null;
        if (UserIdentity != null)
        {
            var uri = string.IsNullOrEmpty(selectedToken.SecurityPolicyUri) ? _identity!.Policy.Uri : selectedToken.SecurityPolicyUri;
            var policy = uri == UaSecurityPolicies.None ? _identity!.Policy : UaSecurityPolicy.Resolve(uri);
            var ephemeralKey = uri == UaSecurityPolicies.None ? Array.Empty<byte>()
                : policy.ReadUserNameKey(created.ResponseHeader.AdditionalHeader, _serverIdentity!.Certificate);
            userToken = policy.EncryptUserName(UserIdentity, selectedToken, _identity!.Certificate, recovery.ClientCertificate,
                _serverIdentity!.Certificate, created.ServerNonce, Security!.SecurityMode, ephemeralKey, TimeProvider);
        }
        try
        {
            var userSignature = new SignatureData();
            IUaEncodable identityToken;
            if (CertificateIdentity != null)
            {
                ArgumentNullException.ThrowIfNull(CertificateIdentity.Certificate);
                if (!CertificateIdentity.Certificate.HasPrivateKey)
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user certificate requires a private signing key.");
                var uri = string.IsNullOrEmpty(selectedToken.SecurityPolicyUri) ? _identity!.Policy.Uri : selectedToken.SecurityPolicyUri;
                var userPolicy = UaSecurityPolicy.Resolve(uri);
                UaCertificateValidator.ValidateUserIdentity(CertificateIdentity.Certificate, TimeProvider.GetUtcNow(), userPolicy);
                var proof = UaSessionSignatureData.Create(userPolicy, false, true, _secure.ChannelThumbprint,
                    recovery.ClientCertificate, created.ServerCertificate, recovery.ClientNonce, created.ServerNonce);
                userSignature = userPolicy.SignApplication(CertificateIdentity.Certificate, proof.Prefix.Span, proof.Nonce.Span);
                identityToken = new X509IdentityToken { PolicyId = selectedToken.PolicyId,
                    CertificateData = CertificateIdentity.Certificate.RawDataMemory.ToArray() };
            }
            else identityToken = userToken ?? (IUaEncodable)new AnonymousIdentityToken { PolicyId = selectedToken.PolicyId };
            var activated = await this.ActivateSessionAsync(new ActivateSessionRequest
            {
                ClientSignature = clientSignature,
                UserIdentityToken = UaMessageEncoding.EncodeExtension(identityToken),
                UserTokenSignature = userSignature
            }, cancellationToken).ConfigureAwait(false);
            if (Security != null) _identity!.Policy.ValidateSessionNonce(activated.ServerNonce, created.ServerNonce);
            return activated;
        }
        finally
        {
            if (userToken?.Password != null) CryptographicOperations.ZeroMemory(userToken.Password);
        }
    }

    /// <summary>
    /// 仅当前成功激活的代次可以发布恢复输入，迟到响应不能替换新会话的挑战。
    /// </summary>
    private void InstallRecovery(UaClientSession session, UaSessionRecovery recovery)
    {
        lock (_sessionGate)
        {
            if (_sessionDisposed || !ReferenceEquals(_session, session))
                throw new UaException(UaStatusCodes.BadSessionClosed, "The session was retired before activation completed.");
            _recovery?.Dispose();
            _recovery = recovery.Clone();
        }
    }

    /// <summary>
    /// 固定独占请求头并在等待结束后解除线编号关联；超时迟到响应无法唤醒下一租期。
    /// </summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default) where T : IUaServiceResponse
        => InvokeSessionAsync(request, decoder, null, cancellationToken);

    /// <summary>
    /// 捕获当前逻辑会话，后继请求及清理始终使用原认证标识；切换到其它会话后明确拒绝。
    /// </summary>
    public IUaServiceTransport CaptureSession()
    {
        var session = Volatile.Read(ref _session);
        if (session == null) throw new UaException(UaStatusCodes.BadSessionClosed, "There is no active session to capture.");
        return new UaSessionTransport(this, session);
    }

    /// <summary>在当前UASC上固定独立Session令牌；空令牌用于CreateSession，创建后用返回的AuthenticationToken取得新的传输。</summary>
    /// <remarks>复用源生成服务入口，应用签名、身份激活和恢复挑战由调用方管理。该传输不拥有连接，也不改变默认会话；重连后须在新通道重新激活并重新绑定。</remarks>
    public IUaServiceTransport CreateSessionTransport(UaNodeId authenticationToken = default)
    {
        if (Channel is not IClientChannel channel || !channel.Online || _secure.ChannelId == 0)
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, "A connected secure channel is required for session invocation.");
        return new UaChannelSessionTransport(this, channel, authenticationToken);
    }

    /// <summary>在已建立UASC上创建固定凭据的无会话传输，不创建Session；非空访问令牌只允许实际加密通道。</summary>
    public IUaServiceTransport CreateSessionlessTransport(UaNodeId accessToken = default)
    {
        if (!accessToken.IsNull && (accessToken.NamespaceIndex != 0 || string.IsNullOrEmpty(accessToken.StringIdentifier)
            || accessToken.StringIdentifier.Length > UaSessionlessOptions.MaximumAccessTokenLength))
            throw new ArgumentException("A sessionless access token must be a bounded String NodeId in namespace zero.", nameof(accessToken));
        if (Channel is not IClientChannel channel || !channel.Online || _secure.ChannelId == 0)
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, "A connected secure channel is required for sessionless invocation.");
        if (!accessToken.IsNull && Security?.SecurityMode != MessageSecurityMode.SignAndEncrypt)
            throw new UaException(UaStatusCodes.BadSecurityModeInsufficient, "An access token requires an encrypted secure channel.");
        return new UaTcpSessionlessTransport(this, channel, accessToken);
    }

    /// <summary>会话绑定与普通服务共用同一路径；捕获的认证头不会被并发发布的新会话替换。</summary>
    internal ValueTask<T> InvokeSessionAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        UaClientSession? expectedSession, CancellationToken cancellationToken) where T : IUaServiceResponse
        => InvokeCoreAsync(request, decoder, expectedSession, null, null, false, cancellationToken);

    /// <summary>固定访问令牌直接进入原发送路径，不借用同通道并存Session，也不因无会话错误退役其认证。</summary>
    internal ValueTask<T> InvokeSessionlessAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, IClientChannel channel,
        UaNodeId accessToken, CancellationToken cancellationToken) where T : IUaServiceResponse
        => InvokeCoreAsync(request, decoder, null, channel, accessToken, false, cancellationToken);

    /// <summary>显式Session与无会话凭据共用编码和通道关联，仅已提交服务的远端Cancel行为不同。</summary>
    internal ValueTask<T> InvokeChannelSessionAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, IClientChannel channel,
        UaNodeId authenticationToken, CancellationToken cancellationToken) where T : IUaServiceResponse
        => InvokeCoreAsync(request, decoder, null, channel, authenticationToken, true, cancellationToken);

    /// <summary>认证、响应关联和取消共用请求状态机；返回的 ValueTask 消费后归还框架池，结果模型仍由调用方独占。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<T> InvokeCoreAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        UaClientSession? expectedSession, IClientChannel? expectedChannel, UaNodeId? accessToken, bool channelSession, CancellationToken cancellationToken) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decoder);
        if (Channel is not IClientChannel channel || !channel.Online)
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA transport is not connected.");
        if (expectedChannel != null && !ReferenceEquals(channel, expectedChannel))
            throw new UaException(UaStatusCodes.BadSecureChannelClosed, "The captured secure channel is no longer current.");
        cancellationToken.ThrowIfCancellationRequested();
        if (request is not OpenSecureChannelRequest && _secure.RenewalRequired)
            await RenewChannelAsync(true, cancellationToken).ConfigureAwait(false);
        var session = accessToken.HasValue ? null : Volatile.Read(ref _session);
        if (expectedSession != null && session?.AuthenticationToken != expectedSession.AuthenticationToken)
            throw new UaException(UaStatusCodes.BadSessionClosed, "The captured logical session is no longer active on this client.");
        using var wait = channel.WaitHandlePool.GetWaitDataAsync(out var sign, OperationTimeout);
        uint requestId;
        lock (_pendingGate)
        {
            do
            {
                requestId = unchecked((uint)++_requestCounter);
            } while (requestId == 0 || !_pending.TryAdd(requestId, sign));
        }
        var submitted = false;
        var completed = false;
        var opening = false;
        try
        {
            if (request is OpenSecureChannelRequest open)
            {
                await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                opening = true;
                if (open.SecurityMode != (Security?.SecurityMode ?? MessageSecurityMode.None) || open.ClientProtocolVersion != 0
                    || open.RequestType != (_secure.ChannelId == 0 ? SecurityTokenRequestType.Issue : SecurityTokenRequestType.Renew))
                    throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The opening request does not match this secure channel.");
                if (Security != null)
                {
                    var nonce = open.ClientNonce ?? _secure.CreateNonce();
                    _identity!.Policy.ValidateChannelNonce(nonce);
                    _openingNonce = nonce?.AsSpan().ToArray();
                }
                else
                    _openingNonce = open.ClientNonce?.AsSpan().ToArray();
                _openingRequestId = requestId;
                _openingTimestamp = TimeProvider.GetTimestamp();
                request = new OpenSecureChannelRequest
                {
                    RequestHeader = open.RequestHeader,
                    ClientProtocolVersion = open.ClientProtocolVersion,
                    RequestType = open.RequestType,
                    SecurityMode = open.SecurityMode,
                    ClientNonce = _openingNonce,
                    RequestedLifetime = open.RequestedLifetime
                };
            }
            var suppliedHeader = request.RequestHeader;
            var header = new UaRequestHeaderSnapshot
            {
                AuthenticationToken = accessToken ?? session?.AuthenticationToken ?? default,
                RequestHandle = requestId,
                Timestamp = DateTime.UtcNow,
                TimeoutHint = suppliedHeader is { TimeoutHint: > 0 } ? suppliedHeader.TimeoutHint : (uint)OperationTimeout,
                ReturnDiagnostics = suppliedHeader?.ReturnDiagnostics ?? 0,
                AuditEntryId = suppliedHeader?.AuditEntryId,
                AdditionalHeader = suppliedHeader?.AdditionalHeader ?? default
            };
            var requestEncodingId = request.BinaryEncodingId;
            var type = request is OpenSecureChannelRequest ? UaTcpMessageType.Open : UaTcpMessageType.Message;
            var body = UaMessageEncoding.EncodeRequestBuffer(request, in header);
            try
            {
                await SendServiceAsync(channel, type, requestId, body, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                UaMessageEncoding.ReturnEncodingBuffer(body);
            }
            submitted = true;
            await wait.WaitAsync(cancellationToken, channel.ClosedToken).ConfigureAwait(false);
            var response = wait.TakeCompletedData() ?? throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA response was not available.");
            T result;
            try
            {
                if (response.Exception != null)
                    throw response.Exception;
                result = response switch
                {
                    UaSegmentedResponse segmented => DecodeResponse(segmented.Body, requestEncodingId, requestId, decoder),
                    UaTcpMessage frame => DecodeResponse(frame.ResponseBody, requestEncodingId, requestId, decoder,
                        deferExtensionBodies: !frame.HasBorrowedResponse),
                    _ => throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA response was not available.")
                };
            }
            catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid or UaStatusCodes.BadSecureChannelIdInvalid)
            {
                RetireSession(session);
                throw;
            }
            finally
            {
                if (response is UaTcpMessage frame)
                    frame.Dispose();
            }
            if (request is CloseSessionRequest)
            {
                RetireSession(session);
            }
            else if (request is ActivateSessionRequest && result is ActivateSessionResponse activated)
            {
                lock (_sessionGate)
                    if (ReferenceEquals(_session, session) && session != null)
                    {
                        if (_recovery?.Metadata.AuthenticationToken == session.AuthenticationToken)
                        {
                            if (Security != null) _identity!.Policy.ValidateSessionNonce(activated.ServerNonce, _recovery.Metadata.ServerNonce);
                            _recovery.Update(activated);
                        }
                        Volatile.Write(ref _sessionActivationStatus, activated.ResponseHeader.ServiceResult);
                    }
            }
            completed = true;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (submitted && (session != null || channelSession && !accessToken.GetValueOrDefault().IsNull)
                && request is not (CancelRequest or CreateSessionRequest or ActivateSessionRequest or CloseSessionRequest)
                && channel.Online && !channel.ClosedToken.IsCancellationRequested)
            {
                await CancelSubmittedRequestAsync(requestId, session, accessToken.HasValue ? channel : null, accessToken, channel.ClosedToken).ConfigureAwait(false);
            }

            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UaException(UaStatusCodes.BadSecureChannelClosed,
                _transportFault?.Message ?? "UA transport closed while waiting for a response.", _transportFault);
        }
        finally
        {
            lock (_pendingGate)
                _pending.Remove(requestId);
            if (opening)
            {
                _openingRequestId = 0;
                if (_openingNonce != null)
                    CryptographicOperations.ZeroMemory(_openingNonce);
                _openingNonce = null;
                _openGate.Release();
                if (submitted && !completed)
                {
                    _transportFault ??= new UaException(UaStatusCodes.BadSecureChannelClosed, "The secure channel opening result is uncertain.");
                    try
                    {
                        channel.WaitHandlePool.CancelAll();
                        await CloseTransportAsync(channel, "UA secure channel opening did not complete.").ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
    }

    /// <summary>
    /// 本地取消已提交服务时发送有界的标准 Cancel；取消失败不覆盖调用方原有的取消结果。
    /// </summary>
    private async ValueTask CancelSubmittedRequestAsync(uint requestHandle, UaClientSession? session,
        IClientChannel? channel, UaNodeId? authenticationToken, CancellationToken closed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closed);
        deadline.CancelAfter(Math.Min(OperationTimeout, 1000));
        try
        {
            await InvokeCoreAsync(new CancelRequest
            {
                RequestHandle = requestHandle
            }, UaProtocolCodec.ReadCancelResponse, session, channel, authenticationToken, false, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// 验证服务编号、句柄及服务状态；ServiceFault 与逐项失败分别处理。
    /// </summary>
    private T DecodeResponse<T>(ReadOnlyMemory<byte> body, uint requestEncodingId, uint requestHandle, UaResponseDecoder<T> decoder,
        bool deferExtensionBodies = true) where T : IUaServiceResponse
    {
        var reader = new UaBinaryReader(body, null, deferExtensionBodies, _metadataTexts, _nodeIdTexts);
        return DecodeResponse(ref reader, requestEncodingId, requestHandle, decoder);
    }

    /// <summary>直接解码由独占帧组成的稳定正文，跨段字段由读取器局部连接，避免合并整个响应。</summary>
    private T DecodeResponse<T>(ReadOnlySequence<byte> body, uint requestEncodingId, uint requestHandle, UaResponseDecoder<T> decoder) where T : IUaServiceResponse
    {
        var reader = new UaBinaryReader(body, cache: _nodeIdTexts, metadataTextCache: _metadataTexts);
        return DecodeResponse(ref reader, requestEncodingId, requestHandle, decoder);
    }

    /// <summary>连续与分段输入复用完全相同的服务身份、请求句柄、状态和尾随字节校验。</summary>
    private static T DecodeResponse<T>(ref UaBinaryReader reader, uint requestEncodingId, uint requestHandle, UaResponseDecoder<T> decoder) where T : IUaServiceResponse
    {
        var typeId = reader.ReadNodeId();
        if (typeId.Kind != 0 || typeId.NamespaceIndex != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UA service response encoding identifier.");
        if (typeId.NumericIdentifier == UaNodeIdValues.ServiceFaultEncodingDefaultBinary)
        {
            var fault = UaProtocolCodec.ReadServiceFault(ref reader);
            reader.EnsureEnd();
            if (fault.ResponseHeader.RequestHandle != requestHandle || (fault.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) == 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "UA ServiceFault has an invalid request handle or status.");
            throw new UaException(fault.ResponseHeader.ServiceResult, "UA server returned a ServiceFault.");
        }
        if (typeId.NumericIdentifier != UaServiceCatalog.ResponseEncodingId(requestEncodingId))
            throw new UaException(UaStatusCodes.BadDecodingError, "UA response type does not match the pending request.");
        var response = decoder(ref reader);
        reader.EnsureEnd();
        if (response.ResponseHeader.RequestHandle != requestHandle)
            throw new UaException(UaStatusCodes.BadDecodingError, "UA response request handle does not match.");
        if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) != 0)
            throw new UaException(response.ResponseHeader.ServiceResult, "UA service failed.");
        return response;
    }

    /// <summary>
    /// 保持一条消息所有分块的顺序；已推进序号后的提交失败结束连接，发送许可不覆盖等待响应阶段。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendServiceAsync(IClientChannel channel, UaTcpMessageType type, uint requestId, ByteBlock bodyBuffer, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bodyLength = bodyBuffer.Length;
            if (_transportFault != null || !channel.Online || channel.ClosedToken.IsCancellationRequested)
                throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA transport is not available for message submission.", _transportFault);
            if (bodyLength > _secure.MaximumMessageLength)
                throw new UaException(UaStatusCodes.BadRequestTooLarge, "UA request exceeds the peer message limit.");
            var capacity = _secure.PayloadCapacity(type);
            if (bodyLength > 0 && capacity == 0 || type == UaTcpMessageType.Open && bodyLength > capacity)
                throw new UaException(UaStatusCodes.BadRequestTooLarge, "UA request cannot fit the negotiated chunk buffer.");
            var frameConstructed = false;
            var reuseBody = bodyLength <= capacity && (type != UaTcpMessageType.Open || !_secure.IsProtected);
            using var frameBuffer = reuseBody || type == UaTcpMessageType.Open && _secure.IsProtected ? null : UaMessageEncoding.CreateBuffer();
            try
            {
                for (var offset = 0; offset < bodyLength;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = Math.Min(capacity, bodyLength - offset);
                    var chunk = offset + length == bodyLength ? (byte)'F' : (byte)'C';
                    var frame = reuseBody ? _secure.EncodeSingleChunk(type, requestId, bodyBuffer)
                        : _secure.EncodeBorrowedChunk(type, chunk, requestId, bodyBuffer.Span.Slice(offset, length), frameBuffer);
                    frameConstructed = true;
                    await SendFrameAsync(channel, frame, cancellationToken).ConfigureAwait(false);
                    offset += length;
                }
            }
            catch (Exception exception) when (frameConstructed)
            {
                OnTransportFault(exception);
                try
                {
                    channel.WaitHandlePool.CancelAll();
                    await CloseTransportAsync(channel, "UA message submission did not complete.").ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                throw;
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>
    /// 校验每个安全分块，在完成时用独立等待签名投递稳定正文。
    /// </summary>
    protected override async ValueTask OnFrameAsync(IClientChannel client, UaTcpMessage message)
    {
        if (message.Header.Type == UaTcpMessageType.Acknowledge)
        {
            var reader = new UaBinaryReader(message.Content.Span[8..]);
            var protocolVersion = reader.ReadUInt32();
            var receiveSize = reader.ReadUInt32();
            var sendSize = reader.ReadUInt32();
            var maximumMessage = reader.ReadUInt32();
            var maximumChunks = reader.ReadUInt32();
            reader.EnsureEnd();
            if (_helloSign < 0 || protocolVersion != 0 || receiveSize < MinimumChunkLength || sendSize < MinimumChunkLength
                || receiveSize > MaximumChunkLength || sendSize > MaximumChunkLength)
                throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Invalid or unexpected UA acknowledgement.");
            _secure.SendChunkLength = (int)receiveSize;
            _receiveChunkLength = (int)sendSize;
            if (maximumMessage != 0)
                _secure.MaximumMessageLength = (int)Math.Min((uint)_secure.MaximumMessageLength, maximumMessage);
            if (maximumChunks != 0)
                _secure.MaximumMessageLength = (int)Math.Min(_secure.MaximumMessageLength,
                    (long)_secure.PayloadCapacity(UaTcpMessageType.Message) * maximumChunks);
            message.Sign = _helloSign;
            client.WaitHandlePool.Set(message);
            return;
        }
        if (message.Header.Type == UaTcpMessageType.Error)
        {
            var reader = new UaBinaryReader(message.Content.Span[8..]);
            var status = reader.ReadUInt32();
            var reason = reader.ReadString();
            throw new UaException(status, reason ?? "UA transport error.");
        }
        if (message.Header.Type is not (UaTcpMessageType.Open or UaTcpMessageType.Message))
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Unexpected UA TCP message on a client channel.");
        if (message.Header.Length > _receiveChunkLength)
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk exceeds the negotiated receive buffer.");
        }

        ByteBlock? receiveBuffer = message.Header.Type != UaTcpMessageType.Open && _secure.UsesEncryptedMessages
            ? UaMessageEncoding.CreateBuffer() : null;
        try
        {
            var secure = receiveBuffer == null ? _secure.DecodeChunk(message, retainSegments: true)
                : _secure.DecodeChunkToBuffer(message, receiveBuffer);
            if (message.Header.Type == UaTcpMessageType.Open && secure.RequestId != _openingRequestId)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "An unsolicited secure channel opening response was received.");
            int sign;
            bool pending;
            lock (_pendingGate)
                pending = _pending.TryGetValue(secure.RequestId, out sign);
            if ((secure.Body != null || secure.Segments != null || secure.Abort != null) && pending)
            {
                if (message.Header.Type == UaTcpMessageType.Open && secure.Body != null)
                {
                    if (secure.RequestId != _openingRequestId)
                        throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "An unsolicited secure channel opening response was received.");
                    var opened = DecodeResponse(secure.Body.Value, OpenRequestEncodingId,
                        secure.RequestId, UaProtocolCodec.ReadOpenSecureChannelResponse);
                    if (opened.SecurityToken.ChannelId != secure.ChannelId || opened.SecurityToken.ChannelId == 0
                        || _secure.ChannelId != 0 && opened.SecurityToken.ChannelId != _secure.ChannelId)
                        throw new UaException(UaStatusCodes.BadSecureChannelIdInvalid, "UA open response has inconsistent channel identifiers.");
                    if (Security != null)
                    {
                        _identity!.Policy.ValidateChannelNonce(opened.ServerNonce, _channelServerNonce);
                    }
                    await _sendGate.WaitAsync(client.ClosedToken).ConfigureAwait(false);
                    try
                    {
                        _secure.InstallToken(opened.SecurityToken.TokenId, opened.SecurityToken.RevisedLifetime, _openingNonce,
                            opened.ServerNonce, true, TimeProvider, _openingTimestamp);
                        _secure.ChannelId = opened.SecurityToken.ChannelId;
                    }
                    finally
                    {
                        _sendGate.Release();
                    }
                    if (_channelServerNonce != null)
                        CryptographicOperations.ZeroMemory(_channelServerNonce);
                    _channelServerNonce = opened.ServerNonce?.AsSpan().ToArray();
                }
                if (secure.Segments is { } segments)
                {
                    client.WaitHandlePool.Set(new UaSegmentedResponse(sign, segments));
                    return;
                }
                message.Sign = sign;
                message.SecureChannelId = secure.ChannelId;
                message.ResponseBody = secure.Body ?? ReadOnlyMemory<byte>.Empty;
                message.Exception = secure.Abort;
                if (receiveBuffer != null && message.ResponseBody.Span.Overlaps(receiveBuffer.TotalMemory.Span))
                {
                    message.SetBorrowedResponse(message.ResponseBody, receiveBuffer);
                    receiveBuffer = null;
                }
                if (!client.WaitHandlePool.Set(message))
                    message.Dispose();
            }
        }
        finally
        {
            receiveBuffer?.Dispose();
        }
    }

    /// <summary>
    /// 先发布真实故障，再取消 Foundation 等待者。
    /// </summary>
    protected override void OnTransportFault(Exception exception)
    {
        _transportFault = exception;
    }

    /// <summary>
    /// 冷路径发布完整会话身份，通知与状态提交有同一顺序，后继会话不会被较晚通知误失效。
    /// </summary>
    private void PublishSession(UaClientSession? session)
    {
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed && session != null, this);
            PublishSessionCore(session);
        }
    }

    /// <summary>
    /// 只有请求捕获的会话仍为当前代次才退役；旧错误或关闭响应不影响新模型缓存。
    /// </summary>
    private void RetireSession(UaClientSession? session)
    {
        lock (_sessionGate)
        {
            if (ReferenceEquals(_session, session))
            {
                PublishSessionCore(null);
                if (session != null && _recovery?.Metadata.AuthenticationToken == session.AuthenticationToken)
                {
                    _recovery.Dispose();
                    _recovery = null;
                }
            }
        }
    }

    /// <summary>
    /// 会话锁内完成唯一实际转换后再同步失效消费者，重复清除不制造额外模型代次。
    /// </summary>
    private void PublishSessionCore(UaClientSession? session)
    {
        if (ReferenceEquals(_session, session))
        {
            return;
        }
        Volatile.Write(ref _sessionActivationStatus, UaStatusCodes.BadSessionNotActivated);
        Volatile.Write(ref _session, session);
        SessionContextChanged?.Invoke();
    }

    /// <summary>
    /// 断开连接后立即取消全部等待，不允许继续使用旧认证状态。
    /// </summary>
    protected override ValueTask<bool> ChannelStopped(IClientChannel channel, bool last)
    {
        _transportFault ??= new UaException(UaStatusCodes.BadSecureChannelClosed, "UA transport was closed.");
        PublishSession(null);
        _secure.Clear();
        if (_channelServerNonce != null)
            CryptographicOperations.ZeroMemory(_channelServerNonce);
        _channelServerNonce = null;
        return base.ChannelStopped(channel, last);
    }

    /// <summary>
    /// 先退役会话再由 Foundation 注销和关闭，避免事件先解除时遗留认证及模型；随后释放独占资源。
    /// </summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        _metadataTexts.Dispose();
        _nodeIdTexts.Dispose();
        lock (_sessionGate)
        {
            _sessionDisposed = true;
            PublishSessionCore(null);
            _recovery?.Dispose();
            _recovery = null;
        }
        var reverseCancellation = _reverseConnectCancellation;
        if (reverseCancellation != null)
        {
            reverseCancellation.Cancel();
            await _connectionGate.WaitAsync().ConfigureAwait(false);
            _connectionGate.Release();
        }
        await base.SafetyDisposeAsync(disposing).ConfigureAwait(false);
        if (Channel is IDisposable disposable)
            disposable.Dispose();
        _options?.Dispose();
        _secure.Clear();
        _identity?.Dispose();
        _serverIdentity?.Dispose();
        reverseCancellation?.Dispose();
    }
}

/// <summary>
/// 认证标识及其引用身份共同标识一次客户端会话，普通业务请求只借用该不可变代次而不分配快照。
/// </summary>
internal sealed record UaClientSession(UaNodeId AuthenticationToken);
