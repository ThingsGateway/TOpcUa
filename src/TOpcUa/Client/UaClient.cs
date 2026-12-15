using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TouchSocket.Core;

using TUtility;

namespace TOpcUa;

/// <summary>
/// UA 客户端，服务请求通过静态编解码器及连接等待池关联。
/// </summary>
public sealed class UaClient : SafetyAsyncDisposableObject, IUaServiceTransport, IUaSessionSource, IUaChannelHandler
{
    /// <summary>当前客户端独占的主动、反向接受或外部物理连接。</summary>
    public IUaChannel? Channel { get; private set; }

    /// <summary>本地接收分块上限，必须在建立连接前固定。</summary>
    public int MaximumChunkLength
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, UaTcpHeader.MinimumChunkLength);
            field = value;
        }
    } = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>本客户端消息的编码与解码限额，配置对象不可变。</summary>
    public UaEncodingLimits Limits
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    } = UaEncodingLimits.Default;

    /// <summary>单条消息允许的分块数，包含最后一块，与字节限额分别校验。</summary>
    public int MaximumMessageChunks
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = UaChunkReassembler.DefaultMaximumChunks;

    /// <summary>为手工输入建立独立分帧状态，帧须在输入失效前消费。</summary>
    public DataHandlingAdapter GetDataAdapter() => new UaTcpDataHandleAdapter(MaximumChunkLength);

    /// <summary>
    /// 握手接收验证使用生成模型的标准编码身份，不在调用链散落数值标识。
    /// </summary>
    private static readonly uint OpenRequestEncodingId = new OpenSecureChannelRequest().BinaryEncodingId;

    /// <summary>
    /// 串行连接建立与 Session 激活，避免交叉使用认证状态。
    /// </summary>
    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    /// <summary>
    /// 首次连接时创建，客户端释放会中止 TCP、反向接纳及 WSS 的在途初始化。
    /// </summary>
    private CancellationTokenSource? _connectionCancellation;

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
    /// 完整 uint 线编号关联本次解码器和等待租约，槽位在请求结束后复用。
    /// </summary>
    private readonly Dictionary<uint, UaPendingResponse> _pending = new();

    /// <summary>保护请求关联、数量和逻辑正文预留，锁内不编码、发送或唤醒等待者。</summary>
    private readonly object _pendingGate = new();

    /// <summary>显式启用预算后，业务和控制请求各自持有至最终响应清理的数量。</summary>
    private int _activeRequests, _activeCancels, _activeOpens;

    /// <summary>只计尚未发送完成的编码正文逻辑字节，发送缓冲归还后即归还此额度。</summary>
    private long _pendingBodyBytes, _cancelBodyBytes, _openingBodyBytes;

    /// <summary>
    /// 当前物理连接独占的 UASC 状态。
    /// </summary>
    private UaSecureConversation _secure = null!;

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
    private int _receiveChunkLength = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>
    /// 在取消等待前保存远端关闭或协议故障，避免丢失真实原因。
    /// </summary>
    private Exception? _transportFault;

    /// <summary>并行服务响应只复用生成器标记的短端点元数据，槽位及最大文本长度固定。</summary>
    private readonly UaMetadataTextCache _metadataTexts = new();

    /// <summary>并发响应共享有界短节点身份，字符串独立于接收缓冲且释放后不再进入缓存。</summary>
    private readonly UaDecodedTextCache _nodeIdTexts = new(concurrent: true);

    /// <summary>
    /// 本实例创建的 TCP 配置与通道，在异步释放中回收。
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
    /// 显式允许在 None 通道发送 UTF-8 用户名密码，默认关闭；服务端仍须公布对应用户策略。
    /// </summary>
    public bool AllowUnsecuredUserName { get; init; }

    /// <summary>None通道加密用户名的接收方约束，默认不允许向发现证书发送密码。</summary>
    public UaClientUserNameTokenSecurityOptions? UserNameTokenSecurity { get; init; }

    /// <summary>
    /// 可选用户名身份，空值沿用匿名；None通道须显式配置接收信任或允许非加密用户名。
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

    /// <summary>服务器修订的会话闲置期限，单位毫秒；没有当前会话时为零。</summary>
    public double RevisedSessionTimeout => Volatile.Read(ref _session)?.Timeout ?? 0;

    /// <summary>
    /// 服务等待期限，单位毫秒，连接握手使用相同预算。
    /// </summary>
    public int OperationTimeout { get; init; } = 10000;

    /// <summary>在原请求期限内完成已开始的普通服务消息，再响应调用方取消；默认保留发送中取消退役通道的行为。</summary>
    public bool CompleteMessageOnCancellation { get; init; }

    /// <summary>可选完整请求与正文预算；未指定时保留原数量和容量行为，超额请求在编码前拒绝而不增加等待队列。</summary>
    public UaClientRequestLimits? RequestLimits { get; init; }

    /// <summary>
    /// 客户端应用 URI，同时用于服务器会话描述。
    /// </summary>
    public string ApplicationUri { get; init; } = "urn:TOpcUa:Client";

    /// <summary>创建会话时发送的客户端应用名称，由本实例独占配置。</summary>
    public string ApplicationName { get; init; } = "TOpcUa";

    /// <summary>创建会话时发送的产品 URI，使用绝对 URI 标识客户端产品。</summary>
    public string ProductUri { get; init; } = "urn:TOpcUa";

    /// <summary>可选会话显示名称，未指定时采用本实例的应用 URI。</summary>
    public string? SessionName { get; init; }

    /// <summary>申请的会话闲置期限，单位毫秒；服务器可在响应中修订为自己的合法范围。</summary>
    public double RequestedSessionTimeout { get; init; } = 60000;

    /// <summary>
    /// 先验证身份再建立通道。接收缓冲按本地分块限额预留，最多预留一个常规分块，以便直接分发完整帧。
    /// </summary>
    /// <remarks>已释放实例在分配通道前拒绝连接；重复连接只拒绝本次请求，失败清理仅处理本次获准建立的连接。</remarks>
    public async ValueTask ConnectAsync(string endpointUrl, CancellationToken cancellationToken = default)
    {
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        if (endpoint.Scheme != "opc.tcp" || endpoint.Port < 1)
            throw new ArgumentException("Expected an opc.tcp endpoint with a port.", nameof(endpointUrl));
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
        RequestLimits?.Validate();
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var lifetime = GetConnectionLifetime();
            if (Channel != null)
                throw new InvalidOperationException("This client already owns a transport; create a new client for another connection.");
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
                ConfigureConnectionSecurity(endpoint);
                startup.Token.ThrowIfCancellationRequested();
                _options = new ChannelOptions
                {
                    MaximumChunkLength = MaximumChunkLength,
                    RemoteUrl = $"tcp://{endpoint.Host}:{endpoint.Port}",
                    ConnectTimeout = OperationTimeout
                };
                var channel = _options.CreateClient(this);
                var transport = _options.Config.GetTransportOption();
                transport.BufferOnDemand = false;
                transport.MaxBufferSize = Math.Min(transport.MaxBufferSize, MaximumChunkLength);
                transport.MinBufferSize = Math.Min(transport.MaxBufferSize, UaTcpHeader.DefaultMaximumChunkLength);
                transport.ReceivePipeOptions = WithInlinePipeReader(transport.ReceivePipeOptions);
                transport.SendPipeOptions = WithInlinePipeReader(transport.SendPipeOptions);
                Channel = channel;
                await channel.SetupAsync(_options.Config).ConfigureAwait(false);
                Endpoint = endpoint;
                await channel.ConnectAsync(startup.Token).ConfigureAwait(false);
                await EstablishChannelAsync(channel, startup.Token).ConfigureAwait(false);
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
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    /// <summary>让已有读任务随管道提交继续处理帧，保留背压水位、内存池和写端调度。</summary>
    private static PipeOptions WithInlinePipeReader(PipeOptions options) =>
        new(options.Pool, PipeScheduler.Inline, options.WriterScheduler, options.PauseWriterThreshold,
            options.ResumeWriterThreshold, options.MinimumSegmentSize, options.UseSynchronizationContext);

    /// <summary>
    /// 在已启动的反向监听器登记精确服务器身份，接纳后复用正常HEL/OPN；不会主动连接业务端点。
    /// </summary>
    /// <remarks>重复连接只拒绝本次请求，保留已有通道及其会话身份。</remarks>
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
        RequestLimits?.Validate();
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var lifetime = GetConnectionLifetime();
            if (Channel != null)
                throw new InvalidOperationException("This client already owns a transport; create a new client for another connection.");
            try
            {
                ConfigureConnectionSecurity(endpoint);
                _receiveChunkLength = Math.Min(_receiveChunkLength, listener.MaximumChunkLength);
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
            Channel = channel;
            if (channel is TcpSessionClientChannel accepted) accepted.Handler = this;
        }
    }

    /// <summary>
    /// 监听器先收到已交接帧时直接交付本状态机，故障仍先记录在客户端再由监听器关闭底层通道。
    /// </summary>
    public async ValueTask ReceiveReverseFrameAsync(IClientChannel channel, UaTcpMessage message)
    {
        try
        {
            if (message.Exception != null) throw message.Exception;
            await OnFrameAsync(channel, message).ConfigureAwait(false);
        }
        catch (Exception exception) { OnTransportFault(exception); throw; }
    }

    /// <summary>由真实 WebSocket 通道交接唯一所有权，复用原 HEL/OPN、服务等待与会话状态机。</summary>
    /// <remarks>准入拒绝保留已有应用身份，未交接的候选通道由调用方释放。</remarks>
    public async ValueTask ConnectWebSocketAsync(Uri endpoint, IClientChannel channel,
        Func<UaClient, Uri, CancellationToken, ValueTask> reconnectTransport, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(OperationTimeout, 1);
        RequestLimits?.Validate();
        ArgumentNullException.ThrowIfNull(TimeProvider);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var lifetime = GetConnectionLifetime();
            if (Channel != null) throw new InvalidOperationException("This client already owns a transport.");
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime);
                ConfigureConnectionSecurity(endpoint);
                startup.Token.ThrowIfCancellationRequested();
                Channel = channel;
                Endpoint = endpoint;
                await channel.ConnectAsync(startup.Token).ConfigureAwait(false);
                await EstablishChannelAsync(channel, startup.Token).ConfigureAwait(false);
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
        }
        finally { _connectionGate.Release(); }
    }

    /// <summary>连接门内原子核对释放状态并取得生命周期令牌，释放者随后取消并等待本次初始化退出。</summary>
    private CancellationToken GetConnectionLifetime()
    {
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed, this);
            return (_connectionCancellation ??= new CancellationTokenSource()).Token;
        }
    }

    /// <summary>真实外部承载关闭后退役本客户端认证代次，不通过虚假的 TCP 事件模拟断线。</summary>
    public ValueTask<bool> ExternalChannelStoppedAsync(IClientChannel channel)
    {
        ChannelStopped(channel);
        return new(true);
    }

    /// <summary>
    /// 普通拨号和反向接纳使用相同的显式证书信任、端点主机及生成密码计划。
    /// </summary>
    private void ConfigureConnectionSecurity(Uri endpoint)
    {
        _secure = new UaSecureConversation(Limits, MaximumMessageChunks);
        _receiveChunkLength = MaximumChunkLength;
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
            RequestHeader = new RequestHeader(),
            RequestType = SecurityTokenRequestType.Issue,
            SecurityMode = Security?.SecurityMode ?? MessageSecurityMode.None,
            RequestedLifetime = 600000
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
            if (Channel is not { Online: true } || _secure.ChannelId == 0)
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
    /// 交换传输配额，ACK 与服务响应共用连接等待池。
    /// </summary>
    private async ValueTask ExchangeHelloAsync(IClientChannel channel, CancellationToken cancellationToken)
    {
        using var wait = channel.WaitHandlePool.GetWaitDataAsync(out var sign, OperationTimeout);
        _helloSign = sign;
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(buffer, Limits);
            writer.WriteUInt32(0);
            writer.WriteUInt32((uint)_receiveChunkLength);
            writer.WriteUInt32((uint)_receiveChunkLength);
            writer.WriteUInt32((uint)Limits.MaxMessageLength);
            writer.WriteUInt32((uint)MaximumMessageChunks);
            writer.WriteString(Endpoint!.AbsoluteUri);
            var bytes = new byte[8 + buffer.WrittenCount];
            new UaTcpHeader(UaTcpMessageType.Hello, (byte)'F', bytes.Length).Write(bytes);
            buffer.WrittenSpan.CopyTo(bytes.AsSpan(8));
            await channel.SendFrameAsync(bytes, cancellationToken).ConfigureAwait(false);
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
                if (!UaEndpointSelector.IsUsableToken(endpoint, token, requestedType, AllowUnsecuredUserName, UserNameTokenSecurity != null))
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
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "会话建立失败后的通道关闭是补偿清理，不能覆盖原始建立异常。")]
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
            if (string.IsNullOrWhiteSpace(ApplicationName) || !Uri.TryCreate(ProductUri, UriKind.Absolute, out _)
                || !double.IsFinite(RequestedSessionTimeout) || RequestedSessionTimeout <= 0)
                throw new ArgumentException("A non-empty application name, absolute product URI and positive finite session timeout are required.");
            if (UserIdentity != null && CertificateIdentity != null)
                throw new InvalidOperationException("A session must select one explicit user identity.");
            if (Security == null && (CertificateIdentity != null || UserIdentity != null && !AllowUnsecuredUserName && UserNameTokenSecurity == null))
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An explicit user identity requires a trusted secure channel.");
            establishing = true;
            var userPolicyUri = _identity?.Policy.Uri;
            if (UserIdentity != null)
            {
                var endpoints = await this.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Endpoint.AbsoluteUri }, cancellationToken).ConfigureAwait(false);
                var offered = SelectSessionToken(endpoints.Endpoints, UserTokenType.UserName);
                userPolicyUri = string.IsNullOrEmpty(offered.SecurityPolicyUri) ? _identity?.Policy.Uri ?? UaSecurityPolicies.None : offered.SecurityPolicyUri;
            }
            clientNonce = RandomNumberGenerator.GetBytes(_identity?.Policy.SessionNonceLength ?? UaBasic256Sha256Parameters.SessionNonceLength);
            var created = await this.CreateSessionAsync(new CreateSessionRequest
            {
                RequestHeader = new RequestHeader
                {
                    AdditionalHeader = UserIdentity != null && userPolicyUri != UaSecurityPolicies.None
                    ? UaSecurityPolicy.Resolve(userPolicyUri).UserNameKeyRequest : default
                },
                ClientDescription = new ApplicationDescription
                {
                    ApplicationUri = ApplicationUri,
                    ProductUri = ProductUri,
                    ApplicationName = new UaLocalizedText(ApplicationName),
                    ApplicationType = ApplicationType.Client
                },
                EndpointUrl = Endpoint.AbsoluteUri,
                SessionName = SessionName ?? ApplicationUri,
                ClientNonce = clientNonce,
                ClientCertificate = _identity?.Encoded.AsSpan().ToArray(),
                RequestedSessionTimeout = RequestedSessionTimeout,
                MaxResponseMessageSize = (uint)Limits.MaxMessageLength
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
            if (created.SessionId.IsNull || created.AuthenticationToken.IsNull || !double.IsFinite(created.RevisedSessionTimeout)
                || created.RevisedSessionTimeout <= 0)
                throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The session response does not contain valid session identifiers or timeout.");
            session = new UaClientSession(created.AuthenticationToken) { Timeout = created.RevisedSessionTimeout };
            if (created.MaxRequestMessageSize != 0)
                _secure.MaximumMessageLength = (int)Math.Min((uint)_secure.MaximumMessageLength, created.MaxRequestMessageSize);
            PublishSession(session);
            var requestedTokenType = CertificateIdentity != null ? UserTokenType.Certificate
                : UserIdentity != null ? UserTokenType.UserName : UserTokenType.Anonymous;
            var selectedToken = SelectSessionToken(created.ServerEndpoints, requestedTokenType);
            if (UserIdentity != null && (string.IsNullOrEmpty(selectedToken.SecurityPolicyUri) ? _identity?.Policy.Uri ?? UaSecurityPolicies.None : selectedToken.SecurityPolicyUri) != userPolicyUri)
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
                    await channel.CloseTransportAsync("UA secure session establishment failed.").ConfigureAwait(false);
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
            session = new UaClientSession(owned.Metadata.AuthenticationToken) { Timeout = owned.Metadata.RevisedSessionTimeout };
            if (owned.Metadata.MaxRequestMessageSize != 0)
                _secure.MaximumMessageLength = (int)Math.Min((uint)_secure.MaximumMessageLength, owned.Metadata.MaxRequestMessageSize);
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
        var client = CreateReplacement();
        try
        {
            await ConnectReplacementAsync(client, recovery.Endpoint, cancellationToken).ConfigureAwait(false);
            await client.RecoverSessionAsync(recovery, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>创建替代客户端，恢复指定发布流中登记的订阅及其交付进度。</summary>
    /// <param name="previousStream">属于当前客户端的发布流。调用前须结束其活动读取或订阅变更。</param>
    /// <param name="cancellationToken">取消连接、会话恢复或订阅操作。</param>
    /// <returns>替代客户端及发布流、按旧订阅编号索引的注册结果，以及原会话是否重新激活。调用方接管新客户端并负责释放旧客户端。</returns>
    public async ValueTask<(UaClient Client, UaPublishStream Stream, IReadOnlyDictionary<uint, UaRecoverableSubscription> Subscriptions, bool Reactivated)>
        ReconnectSubscriptionsAsync(UaPublishStream previousStream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previousStream);
        using var operation = previousStream.AcquireOperation();
        var subscriptions = previousStream.GetRegistrations(this);
        UaSessionRecovery? recovery;
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_sessionDisposed, this);
            recovery = _recovery?.Clone();
        }
        using var credentials = recovery;
        var endpoint = recovery?.Endpoint ?? Endpoint ?? throw new InvalidOperationException("No OPC UA endpoint is available for recovery.");
        var client = CreateReplacement();
        var restored = new Dictionary<uint, UaRecoverableSubscription>(subscriptions.Length);
        var reactivated = false;
        var opened = false;
        try
        {
            await ConnectReplacementAsync(client, endpoint, cancellationToken).ConfigureAwait(false);
            if (recovery != null)
            {
                try
                {
                    await client.RecoverSessionAsync(recovery, cancellationToken).ConfigureAwait(false);
                    reactivated = true;
                    lock (_sessionGate)
                    {
                        if (_recovery?.Metadata.AuthenticationToken == recovery.Metadata.AuthenticationToken)
                        {
                            var updated = client.CaptureSessionRecovery();
                            _recovery.Dispose();
                            _recovery = updated;
                        }
                    }
                }
                catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionIdInvalid or UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionNotActivated) { }
            }
            if (!reactivated)
            {
                await client.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
                opened = true;
            }
            var transport = client.CaptureSession();
            var stream = previousStream.ForReplacement(transport);
            foreach (var old in subscriptions)
            {
                var lost = old.SubscriptionId == previousStream.UnrecoverableSubscriptionId;
                var replacement = await old.RestoreAsync(transport, reactivated, lost, cancellationToken).ConfigureAwait(false);
                restored.Add(old.SubscriptionId, replacement);
                var retained = ReferenceEquals(old, replacement);
                stream.Track(replacement, retained ? previousStream.GetNextSequence(old.SubscriptionId) : 1u);
            }
            stream.RestoreAcknowledgements(previousStream, restored);
            return (client, stream, restored, reactivated);
        }
        catch (Exception error)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var preserved = false;
                foreach (var source in subscriptions)
                {
                    if (!restored.TryGetValue(source.SubscriptionId, out var replacement)) continue;
                    if (ReferenceEquals(source, replacement)) { preserved = true; continue; }
                    try { await replacement.DeleteAsync(client, cleanup.Token).ConfigureAwait(false); }
                    catch (Exception cleanupError) { error.Data["UaSubscriptionCleanupError"] = cleanupError; }
                }
                if (opened)
                    await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = !preserved }, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception cleanupError) { error.Data["UaSubscriptionCleanupError"] = cleanupError; }
            finally { await client.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    /// <summary>沿用当前客户端的身份、超时、传输限制和选定的安全策略建立候选实例。</summary>
    private UaClient CreateReplacement() => new()
    {
        ApplicationUri = ApplicationUri,
        ApplicationName = ApplicationName,
        ProductUri = ProductUri,
        SessionName = SessionName,
        RequestedSessionTimeout = RequestedSessionTimeout,
        Security = Security,
        UserIdentity = UserIdentity,
        CertificateIdentity = CertificateIdentity,
        AllowUnsecuredUserName = AllowUnsecuredUserName,
        UserNameTokenSecurity = UserNameTokenSecurity,
        OperationTimeout = OperationTimeout,
        CompleteMessageOnCancellation = CompleteMessageOnCancellation,
        RequestLimits = RequestLimits,
        TimeProvider = TimeProvider,
        Limits = Limits,
        MaximumChunkLength = MaximumChunkLength,
        MaximumMessageChunks = MaximumMessageChunks
    };

    /// <summary>用原传输入口建立替代通道，反向连接继续使用其专用连接委托。</summary>
    private async ValueTask ConnectReplacementAsync(UaClient client, Uri endpoint, CancellationToken token)
    {
        if (_reconnectTransport is { } connect) await connect(client, endpoint, token).ConfigureAwait(false);
        else await client.ConnectAsync(endpoint.AbsoluteUri, token).ConfigureAwait(false);
    }

    /// <summary>
    /// 初次激活和恢复共用同一生成请求、应用证明及用户证明，成功响应还必须提供全新的服务器挑战。
    /// </summary>
    private async ValueTask<ActivateSessionResponse> ActivateIdentityAsync(UaSessionRecovery recovery, CancellationToken cancellationToken)
    {
        if (Security == null && (CertificateIdentity != null || UserIdentity != null && !AllowUnsecuredUserName && UserNameTokenSecurity == null))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An explicit user identity requires a trusted secure channel or an enabled unsecured username policy.");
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
            var uri = string.IsNullOrEmpty(selectedToken.SecurityPolicyUri) ? _identity?.Policy.Uri ?? UaSecurityPolicies.None : selectedToken.SecurityPolicyUri;
            if (Security == null)
            {
                if (uri == UaSecurityPolicies.None)
                    userToken = UaUserNameToken.Plaintext(UserIdentity, selectedToken.PolicyId, MessageSecurityMode.None, AllowUnsecuredUserName);
                else
                {
                    var recipient = UserNameTokenSecurity
                        ?? throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An encrypted username requires explicit recipient trust.");
                    using var expected = UaCertificateChain.Read(recipient.ServerCertificate);
                    using var actual = UaCertificateChain.Read(created.ServerCertificate);
                    if (!actual.Certificate.RawDataMemory.Span.SequenceEqual(expected.Certificate.RawDataMemory.Span))
                        throw new UaException(UaStatusCodes.BadCertificateInvalid, "The username recipient differs from the selected server.");
                    var policy = UaSecurityPolicy.Resolve(uri);
                    if (policy is not UaRsaSecurityPolicy)
                        throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The independent username policy requires RSA.");
                    recipient.CertificateValidator.ValidateChain(actual.Encoded, recipient.ServerApplicationUri, recovery.Endpoint.Host, uri);
                    policy.ValidateSessionNonce(created.ServerNonce, null);
                    userToken = policy.EncryptUserName(UserIdentity, selectedToken, actual.Certificate, default,
                        actual.Certificate, created.ServerNonce, MessageSecurityMode.None, default, TimeProvider);
                }
            }
            else
            {
                var policy = uri == UaSecurityPolicies.None ? _identity!.Policy : UaSecurityPolicy.Resolve(uri);
                var ephemeralKey = uri == UaSecurityPolicies.None ? Array.Empty<byte>()
                    : policy.ReadUserNameKey(created.ResponseHeader.AdditionalHeader, _serverIdentity!.Certificate);
                userToken = policy.EncryptUserName(UserIdentity, selectedToken, _identity!.Certificate, recovery.ClientCertificate,
                    _serverIdentity!.Certificate, created.ServerNonce, Security.SecurityMode, ephemeralKey, TimeProvider);
            }
        }
        UaExtensionObject encodedIdentity = default;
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
                identityToken = new X509IdentityToken
                {
                    PolicyId = selectedToken.PolicyId,
                    CertificateData = CertificateIdentity.Certificate.RawDataMemory.ToArray()
                };
            }
            else identityToken = userToken ?? (IUaEncodable)new AnonymousIdentityToken { PolicyId = selectedToken.PolicyId };
            encodedIdentity = UaMessageEncoding.EncodeExtension(identityToken);
            var activated = await this.ActivateSessionAsync(new ActivateSessionRequest
            {
                ClientSignature = clientSignature,
                UserIdentityToken = encodedIdentity,
                UserTokenSignature = userSignature
            }, cancellationToken).ConfigureAwait(false);
            if (Security != null) _identity!.Policy.ValidateSessionNonce(activated.ServerNonce, created.ServerNonce);
            return activated;
        }
        finally
        {
            if (userToken?.Password != null) CryptographicOperations.ZeroMemory(userToken.Password);
            if (userToken != null && encodedIdentity.Body != null) CryptographicOperations.ZeroMemory(encodedIdentity.Body);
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

    /// <summary>超额请求在调用公开编码器和租用响应源之前拒绝，不将它们转存为无界排队对象。</summary>
    internal void EnterRequest(UaClientRequestKind kind)
    {
        lock (_pendingGate)
        {
            var count = kind switch { UaClientRequestKind.Open => _activeOpens, UaClientRequestKind.Cancel => _activeCancels, _ => _activeRequests };
            var maximum = kind == UaClientRequestKind.Service
                ? RequestLimits!.MaximumPendingRequests : RequestLimits!.MaximumControlRequestsPerKind;
            if (count >= maximum)
                throw new UaException(UaStatusCodes.BadTooManyOperations, "The UA pending request capacity has been reached.");
            if (kind == UaClientRequestKind.Open) _activeOpens++;
            else if (kind == UaClientRequestKind.Cancel) _activeCancels++;
            else _activeRequests++;
        }
    }

    /// <summary>原请求及其内部清理全部结束后归还数量资格，等待响应期间仍保持占用。</summary>
    internal void ReleaseRequest(UaClientRequestKind kind)
    {
        lock (_pendingGate)
        {
            if (kind == UaClientRequestKind.Open) _activeOpens--;
            else if (kind == UaClientRequestKind.Cancel) _activeCancels--;
            else _activeRequests--;
        }
    }

    /// <summary>按实际请求类型固定控制职责，外部编码编号不能占用内部开通或取消资格。</summary>
    private static UaClientRequestKind RequestKind(IUaServiceRequest request) => request switch
    {
        OpenSecureChannelRequest => UaClientRequestKind.Open,
        CancelRequest => UaClientRequestKind.Cancel,
        _ => UaClientRequestKind.Service
    };

    /// <summary>原请求同步写入前申请逻辑正文增量；业务和控制分别计费，失败不先扩容正文缓冲。</summary>
    internal int ReserveRequestBody(int minimum, int preferred, UaClientRequestKind kind)
    {
        lock (_pendingGate)
        {
            var current = kind switch { UaClientRequestKind.Open => _openingBodyBytes, UaClientRequestKind.Cancel => _cancelBodyBytes, _ => _pendingBodyBytes };
            var maximum = kind == UaClientRequestKind.Service
                ? RequestLimits!.MaximumPendingBodyBytes : RequestLimits!.MaximumControlBodyBytesPerKind;
            var available = maximum - current;
            if (minimum > available)
                throw new UaException(UaStatusCodes.BadResourceUnavailable, "The UA pending request body budget has been reached.");
            var bytes = (int)Math.Min(available, preferred);
            if (kind == UaClientRequestKind.Open) _openingBodyBytes += bytes;
            else if (kind == UaClientRequestKind.Cancel) _cancelBodyBytes += bytes;
            else _pendingBodyBytes += bytes;
            return bytes;
        }
    }

    /// <summary>实际缓冲结束借用后归还逻辑正文增量，响应仍在途时继续保留请求数量资格。</summary>
    internal void ReleaseRequestBody(int bytes, UaClientRequestKind kind)
    {
        lock (_pendingGate)
        {
            if (kind == UaClientRequestKind.Open) _openingBodyBytes -= bytes;
            else if (kind == UaClientRequestKind.Cancel) _cancelBodyBytes -= bytes;
            else _pendingBodyBytes -= bytes;
        }
    }

    /// <summary>
    /// 认证、响应关联和取消共用请求状态机；受保护OPN独占保留nonce供密钥派生，None OPN直接编码到受准入的正文。
    /// 返回的 ValueTask 消费后归还框架池，结果模型仍由调用方独占。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "开通失败的安全通道需要关闭，清理失败不能覆盖原始请求或取消结果。")]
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
        using var admission = RequestLimits == null ? null : new UaClientRequestLease(this, RequestKind(request));
        if (request is not OpenSecureChannelRequest && _secure.RenewalRequired)
            await RenewChannelAsync(true, cancellationToken).ConfigureAwait(false);
        var session = accessToken.HasValue ? null : Volatile.Read(ref _session);
        if (expectedSession != null && session?.AuthenticationToken != expectedSession.AuthenticationToken)
            throw new UaException(UaStatusCodes.BadSessionClosed, "The captured logical session is no longer active on this client.");
        var expires = TUtility.Runtime.TickCount64 + OperationTimeout;
        using var wait = channel.WaitHandlePool.GetWaitDataAsync(out var sign, OperationTimeout);
        uint requestId;
        var requestEncodingId = request.BinaryEncodingId;
        lock (_pendingGate)
        {
            do
            {
                requestId = unchecked((uint)++_requestCounter);
            } while (requestId == 0 || _pending.ContainsKey(requestId));
            _pending.Add(requestId, UaPendingResponse.Create(requestEncodingId, requestId, decoder, session, wait));
        }
        var submitted = false;
        var completed = false;
        var opening = false;
        var completeMessage = CompleteMessageOnCancellation && request is not (OpenSecureChannelRequest or CancelRequest);
        try
        {
            if (request is OpenSecureChannelRequest open)
            {
                await WaitForRequestGateAsync(_openGate, wait, expires, cancellationToken, RequestClosedToken(channel)).ConfigureAwait(false);
                opening = true;
                if (open.SecurityMode != (Security?.SecurityMode ?? MessageSecurityMode.None) || open.ClientProtocolVersion != 0
                    || open.RequestType != (_secure.ChannelId == 0 ? SecurityTokenRequestType.Issue : SecurityTokenRequestType.Renew))
                    throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The opening request does not match this secure channel.");
                byte[]? openNonce;
                if (Security != null)
                {
                    var nonce = open.ClientNonce ?? _secure.CreateNonce();
                    _identity!.Policy.ValidateChannelNonce(nonce);
                    _openingNonce = nonce?.AsSpan().ToArray();
                    openNonce = _openingNonce;
                }
                else
                {
                    _openingNonce = null;
                    openNonce = open.ClientNonce;
                }
                _openingRequestId = requestId;
                _openingTimestamp = TimeProvider.GetTimestamp();
                request = new OpenSecureChannelRequest
                {
                    RequestHeader = open.RequestHeader,
                    ClientProtocolVersion = open.ClientProtocolVersion,
                    RequestType = open.RequestType,
                    SecurityMode = open.SecurityMode,
                    ClientNonce = openNonce,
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
            var type = request is OpenSecureChannelRequest ? UaTcpMessageType.Open : UaTcpMessageType.Message;
            var body = admission == null ? UaMessageEncoding.EncodeRequestBuffer(request, in header, Limits)
                : admission.Encode(request, in header, Limits);
            try
            {
                await SendServiceAsync(channel, type, requestId, body, wait, expires,
                    completeMessage, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (admission == null) UaMessageEncoding.ReturnEncodingBuffer(body);
                else admission.ReleaseBody();
            }
            submitted = true;
            if (completeMessage) cancellationToken.ThrowIfCancellationRequested();
            await wait.WaitAsync(cancellationToken, channel.ClosedToken).ConfigureAwait(false);
            var response = wait.TakeCompletedData() ?? throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA response was not available.");
            T result;
            try
            {
                if (response.Exception != null)
                    throw response.Exception;
                result = response is UaTcpMessage { Response: T decoded } ? decoded
                    : throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA response was not available.");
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

            if (completeMessage) cancellationToken.ThrowIfCancellationRequested();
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
                        await channel.CloseTransportAsync("UA secure channel opening did not complete.").ConfigureAwait(false);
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
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "远端取消为有界的尽力操作，其失败不能覆盖调用方原有的取消结果。")]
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
        bool deferExtensionBodies = true, UaDecodedTextCache? textCache = null) where T : IUaServiceResponse
    {
        var reader = new UaBinaryReader(body, Limits, deferExtensionBodies, _metadataTexts, _nodeIdTexts, textCache);
        return DecodeResponse(ref reader, requestEncodingId, requestHandle, decoder);
    }

    /// <summary>在接收回调中解码借用正文，可变字段和扩展正文立即取得独立存储。</summary>
    private IUaServiceResponse? ReadResponse(UaSecureMessage message, in UaPendingResponse pending, out UaException? serviceError)
    {
        var reader = message.Segments is { } segments
            ? new UaBinaryReader(segments, Limits, cache: _nodeIdTexts, deferExtensionBodies: false,
                metadataTextCache: _metadataTexts, responseTextCache: pending.Session?.Texts)
            : new UaBinaryReader(message.Body!.Value, Limits, false, _metadataTexts, _nodeIdTexts, pending.Session?.Texts,
                pending.Session?.Bodies);
        return pending.Read(ref reader, out serviceError);
    }

    /// <summary>连续与分段输入复用完全相同的服务身份、请求句柄、状态和尾随字节校验。</summary>
    internal static T DecodeResponse<T>(ref UaBinaryReader reader, uint requestEncodingId, uint requestHandle, UaResponseDecoder<T> decoder) where T : IUaServiceResponse
    {
        var response = ReadResponse(ref reader, requestEncodingId, requestHandle, decoder, out var serviceError);
        if (serviceError != null) throw serviceError;
        return response!;
    }

    /// <summary>在原始正文有效时校验坏服务响应，将服务错误交给请求等待者抛出。非法编码仍在解码处抛出。</summary>
    internal static T? ReadResponse<T>(ref UaBinaryReader reader, uint requestEncodingId, uint requestHandle,
        UaResponseDecoder<T> decoder, out UaException? serviceError) where T : IUaServiceResponse
    {
        serviceError = null;
        var typeId = reader.ReadNodeId();
        if (typeId.Kind != 0 || typeId.NamespaceIndex != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid UA service response encoding identifier.");
        if (typeId.NumericIdentifier == UaNodeIdValues.ServiceFaultEncodingDefaultBinary)
        {
            var fault = UaProtocolCodec.ReadServiceFault(ref reader);
            reader.EnsureEnd();
            if (fault.ResponseHeader.RequestHandle != requestHandle || (fault.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) == 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "UA ServiceFault has an invalid request handle or status.");
            serviceError = new UaException(fault.ResponseHeader.ServiceResult,
                $"UA server returned a ServiceFault (0x{fault.ResponseHeader.ServiceResult:X8}).")
            { IsServiceResponse = true };
            return default;
        }
        if (typeId.NumericIdentifier != UaServiceCatalog.ResponseEncodingId(requestEncodingId))
            throw new UaException(UaStatusCodes.BadDecodingError, "UA response type does not match the pending request.");
        var source = reader;
        var response = decoder(ref reader);
        reader.EnsureEnd();
        if (response.ResponseHeader.RequestHandle != requestHandle)
            throw new UaException(UaStatusCodes.BadDecodingError, "UA response request handle does not match.");
        if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) != 0)
        {
            serviceError = new UaException(response.ResponseHeader.ServiceResult, "UA service failed.")
            {
                IsServiceResponse = UaMessageEncoding.MatchesServiceError(ref source, typeId.NumericIdentifier,
                    requestHandle, response.ResponseHeader.ServiceResult)
            };
            return default;
        }
        return response;
    }

    /// <summary>
    /// 保持一条消息所有分块的顺序；已推进序号后的提交失败结束连接，发送许可不覆盖等待响应阶段。
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "发送失败已记录为通道故障，关闭失败不能替换原始发送异常。")]
    private async ValueTask SendServiceAsync(IClientChannel channel, UaTcpMessageType type, uint requestId, ByteBlock bodyBuffer,
        TUtility.AsyncWaitLease<UaTcpMessage> wait, long expires, bool completeMessage, CancellationToken cancellationToken)
    {
        await WaitForRequestGateAsync(_sendGate, wait, expires, cancellationToken, RequestClosedToken(channel)).ConfigureAwait(false);
        try
        {
            var bodyLength = bodyBuffer.Length;
            if (_transportFault != null || !channel.Online || RequestClosedToken(channel).IsCancellationRequested)
                throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA transport is not available for message submission.", _transportFault);
            if (bodyLength > _secure.MaximumMessageLength)
                throw new UaException(UaStatusCodes.BadRequestTooLarge, "UA request exceeds the peer message limit.");
            var capacity = _secure.PayloadCapacity(type);
            if (bodyLength > 0 && capacity == 0 || type == UaTcpMessageType.Open && bodyLength > capacity)
                throw new UaException(UaStatusCodes.BadRequestTooLarge, "UA request cannot fit the negotiated chunk buffer.");
            var frameConstructed = false;
            var reuseBody = bodyLength <= capacity && (type != UaTcpMessageType.Open || !_secure.IsProtected);
            using var frameBuffer = reuseBody || type == UaTcpMessageType.Open && _secure.IsProtected ? null : UaMessageEncoding.CreateBuffer();
            using var completionDeadline = completeMessage && type == UaTcpMessageType.Message
                ? CancellationTokenSource.CreateLinkedTokenSource(channel.ClosedToken) : null;
            if (completionDeadline != null)
                completionDeadline.CancelAfter((int)Math.Clamp(expires - TUtility.Runtime.TickCount64, 1, int.MaxValue));
            var sendToken = completionDeadline?.Token ?? cancellationToken;
            try
            {
                for (var offset = 0; offset < bodyLength;)
                {
                    if (!frameConstructed) CheckRequestDeadline(wait, expires, cancellationToken);
                    sendToken.ThrowIfCancellationRequested();
                    var length = Math.Min(capacity, bodyLength - offset);
                    var chunk = offset + length == bodyLength ? (byte)'F' : (byte)'C';
                    var frame = reuseBody ? _secure.EncodeSingleChunk(type, requestId, bodyBuffer)
                        : _secure.EncodeBorrowedChunk(type, chunk, requestId, bodyBuffer.Span.Slice(offset, length), frameBuffer);
                    frameConstructed = true;
                    await channel.SendFrameAsync(frame, sendToken).ConfigureAwait(false);
                    offset += length;
                }
            }
            catch (Exception exception)
            {
                var expired = completionDeadline?.IsCancellationRequested == true
                    && !channel.ClosedToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                if (frameConstructed)
                {
                    OnTransportFault(exception);
                    try
                    {
                        channel.WaitHandlePool.CancelAll();
                        await channel.CloseTransportAsync("UA message submission did not complete.").ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
                if (exception is OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (expired) throw new TimeoutException("UA request expired while submitting a message.", exception);
                }
                throw;
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>主动 TCP 连接以接收排空为排队终点，其他通道沿用各自的关闭令牌。</summary>
    private static CancellationToken RequestClosedToken(IClientChannel channel) =>
        channel is TcpClientChannel { RequestClosedToken: { CanBeCanceled: true } token } ? token : channel.ClosedToken;

    /// <summary>发送与开通排队共用原请求期限；无争用直接取得许可，仅真实等待时使用信号量的有界等待。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask WaitForRequestGateAsync(SemaphoreSlim gate, TUtility.AsyncWaitLease<UaTcpMessage> wait,
        long expires, CancellationToken cancellationToken, CancellationToken closed)
    {
        var acquired = gate.Wait(0, cancellationToken);
        try
        {
            if (!acquired)
            {
                CheckRequestDeadline(wait, expires, cancellationToken);
                var remaining = (int)Math.Clamp(expires - TUtility.Runtime.TickCount64, 0, int.MaxValue);
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed);
                try { acquired = await gate.WaitAsync(remaining, cancellation.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }
            }
            CheckRequestDeadline(wait, expires, cancellationToken);
            if (!acquired) throw new TimeoutException();
        }
        catch
        {
            if (acquired) gate.Release();
            throw;
        }
    }

    /// <summary>发送前检查调用方取消、通道取消和请求期限，分别报告取消或超时。</summary>
    private static void CheckRequestDeadline(TUtility.AsyncWaitLease<UaTcpMessage> wait, long expires, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = wait.Status;
        if (status == WaitDataStatus.Canceled) throw new OperationCanceledException();
        if (status == WaitDataStatus.Overtime || TUtility.Runtime.TickCount64 >= expires) throw new TimeoutException();
    }

    /// <summary>
    /// 普通分块在接收回调内同步解码并交付独立响应；开通通道需要等待密钥安装。
    /// </summary>
    private ValueTask OnFrameAsync(IClientChannel client, UaTcpMessage message)
    {
        if (message.Header.Type == UaTcpMessageType.Acknowledge)
        {
            var reader = new UaBinaryReader(message.Content.Span[8..], Limits);
            var protocolVersion = reader.ReadUInt32();
            var receiveSize = reader.ReadUInt32();
            var sendSize = reader.ReadUInt32();
            var maximumMessage = reader.ReadUInt32();
            var maximumChunks = reader.ReadUInt32();
            reader.EnsureEnd();
            if (_helloSign < 0 || protocolVersion != 0 || receiveSize < UaTcpHeader.MinimumChunkLength || sendSize < UaTcpHeader.MinimumChunkLength
                || receiveSize > _receiveChunkLength || sendSize > _receiveChunkLength)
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
            return ValueTask.CompletedTask;
        }
        if (message.Header.Type == UaTcpMessageType.Error)
        {
            var reader = new UaBinaryReader(message.Content.Span[8..], Limits);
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

        if (message.Header.Type == UaTcpMessageType.Open)
            return ReceiveOpeningAsync(client, message);

        var receiveBuffer = _secure.UsesEncryptedMessages ? UaMessageEncoding.RentEncodingBuffer() : null;
        try
        {
            using var secure = _secure.DecodeBorrowedChunk(message, receiveBuffer);
            if (TryGetPendingResponse(in secure, out var pending))
                CompleteResponse(message, in secure, in pending);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(receiveBuffer);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>开通响应的借用正文保留到密钥安装和请求解码完成，取消等待发送门时同样释放。</summary>
    private async ValueTask ReceiveOpeningAsync(IClientChannel client, UaTcpMessage message)
    {
        using var secure = _secure.DecodeBorrowedChunk(message);
        if (secure.RequestId != _openingRequestId)
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "An unsolicited secure channel opening response was received.");
        if (!TryGetPendingResponse(in secure, out var pending)) return;
        if (secure.Body is { } body)
        {
            if (secure.RequestId != _openingRequestId)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "An unsolicited secure channel opening response was received.");
            var opened = DecodeResponse(body, OpenRequestEncodingId, secure.RequestId, UaProtocolCodec.ReadOpenSecureChannelResponse);
            if (opened.SecurityToken.ChannelId != secure.ChannelId || opened.SecurityToken.ChannelId == 0
                || _secure.ChannelId != 0 && opened.SecurityToken.ChannelId != _secure.ChannelId)
                throw new UaException(UaStatusCodes.BadSecureChannelIdInvalid, "UA open response has inconsistent channel identifiers.");
            if (Security != null)
                _identity!.Policy.ValidateChannelNonce(opened.ServerNonce, _channelServerNonce);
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
        CompleteResponse(message, in secure, in pending);
    }

    /// <summary>只在重组完成或中止时查找请求，在锁内取得本次等待租约。</summary>
    private bool TryGetPendingResponse(in UaSecureMessage secure, out UaPendingResponse pending)
    {
        if (secure.Body != null || secure.Segments != null || secure.Abort != null)
        {
            lock (_pendingGate) return _pending.TryGetValue(secure.RequestId, out pending);
        }
        pending = default;
        return false;
    }

    /// <summary>把同步解码产生的模型或错误交给对应租约。迟到的已解码响应立即解除引用。</summary>
    private void CompleteResponse(UaTcpMessage message, in UaSecureMessage secure, in UaPendingResponse pending)
    {
        message.Sign = pending.Wait.Sign;
        message.SecureChannelId = secure.ChannelId;
        if (secure.Abort is { } abort)
            message.Exception = abort;
        else
        {
            try
            {
                message.Response = ReadResponse(secure, in pending, out var serviceError);
                message.Exception = serviceError;
            }
            catch (Exception exception) { message.Exception = exception; }
        }
        if (!pending.Wait.Set(message))
            message.Dispose();
    }

    /// <summary>
    /// 先发布真实故障，再取消连接上的等待者。
    /// </summary>
    private void OnTransportFault(Exception exception)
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
        _session?.Bodies.Retire();
        _session?.Texts.Dispose();
        Volatile.Write(ref _sessionActivationStatus, UaStatusCodes.BadSessionNotActivated);
        Volatile.Write(ref _session, session);
        SessionContextChanged?.Invoke();
    }

    /// <summary>
    /// 断开连接后立即取消全部等待，不允许继续使用旧认证状态。
    /// </summary>
    private void ChannelStopped(IClientChannel channel)
    {
        _transportFault ??= new UaException(UaStatusCodes.BadSecureChannelClosed, "UA transport was closed.");
        PublishSession(null);
        _secure?.Clear();
        if (_channelServerNonce != null)
            CryptographicOperations.ZeroMemory(_channelServerNonce);
        _channelServerNonce = null;
        channel.WaitHandlePool.CancelAll();
    }

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.OnFrameAsync(IClientChannel channel, UaTcpMessage message) => OnFrameAsync(channel, message);

    /// <inheritdoc/>
    ValueTask IUaChannelHandler.ChannelStoppedAsync(IClientChannel channel)
    {
        ChannelStopped(channel);
        return default;
    }

    /// <inheritdoc/>
    void IUaChannelHandler.OnTransportFault(Exception exception) => OnTransportFault(exception);

    /// <summary>
    /// 先退役会话并取消初始化，再关闭物理流和排空连接操作，最后释放独占资源。
    /// </summary>
    protected override async Task SafetyDisposeAsync(bool disposing)
    {
        CancellationTokenSource? connectionCancellation;
        lock (_sessionGate)
        {
            _sessionDisposed = true;
            connectionCancellation = _connectionCancellation;
            PublishSessionCore(null);
            _recovery?.Dispose();
            _recovery = null;
        }
        connectionCancellation?.Cancel();
        if (disposing && Channel != null)
            await Channel.CloseAsync("The UA device is stopping.", CancellationToken.None).ConfigureAwait(false);
        if (connectionCancellation != null)
        {
            await _connectionGate.WaitAsync().ConfigureAwait(false);
            _connectionGate.Release();
        }
        _metadataTexts.Dispose();
        _nodeIdTexts.Dispose();
        if (Channel is IDisposable disposable)
            disposable.Dispose();
        _options?.Dispose();
        _secure?.Clear();
        _identity?.Dispose();
        _serverIdentity?.Dispose();
        connectionCancellation?.Dispose();
    }
}

