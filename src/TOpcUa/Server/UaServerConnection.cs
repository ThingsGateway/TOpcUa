using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>
/// TCP连接或HTTPS请求独占的服务上下文，逻辑会话由服务器保留并显式绑定对应传输通道。
/// </summary>
internal sealed class UaServerConnection : IUaServiceHandler, IAsyncDisposable
{
    /// <summary>单会话浏览续点的实际上限，与标准服务器能力属性共用同一预算。</summary>
    internal const int MaximumBrowseContinuationPoints = 256;
    /// <summary>单次服务准入的操作项上限，同时约束临时读取结果池的最大保留档位。</summary>
    internal const int MaximumServiceOperations = 10000;
    /// <summary>
    /// 业务地址空间与监听所属服务器。
    /// </summary>
    private readonly UaServer _server;

    /// <summary>本通道独占的证书和私钥快照，不因服务器在线证书轮换改变会话签名及解密身份。</summary>
    private UaApplicationIdentity? _identity;

    /// <summary>仅用于ApplyChanges识别旧通道，公开材料不携带私钥句柄。</summary>
    internal object? IdentityEpoch => Volatile.Read(ref _identity)?.Epoch;
    /// <summary>该通道首次握手通过的不可变信任代次，配置更新后用于精确重新验证。</summary>
    internal UaCertificateValidator? ValidatedTrust => Volatile.Read(ref _validatedTrust);
    /// <summary>握手与维护线程通过发布屏障交换已验证代次，不复用旧的授权结果。</summary>
    private UaCertificateValidator? _validatedTrust;
    /// <summary>维护线程只读取不可变公开链，检查失败才关闭受影响连接，已释放证书句柄不参与重验。</summary>
    internal bool IsTrusted(UaCertificateValidator validator)
    {
        var peer = Volatile.Read(ref _peerIdentity); var identity = Volatile.Read(ref _identity);
        if (peer == null || identity == null) return true;
        try { validator.ValidateChain(peer.Encoded, _peerApplicationUri!, securityPolicyUri: identity.Policy.Uri); Volatile.Write(ref _validatedTrust, validator); return true; }
        catch (UaException) { return false; }
    }

    /// <summary>
    /// 当前实际连接，不能跨会话借用。
    /// </summary>
    private readonly IClientChannel? _channel;

    /// <summary>单连接接收顺序独占短身份缓存，解码后的请求只保留不可变字符串。</summary>
    private readonly UaDecodedTextCache? _nodeIdTextCache;

    /// <summary>HTTPS 请求绑定的逻辑通道，空值表示 TCP 或 WebSocket 连接。</summary>
    private readonly UaHttpsServerTransport? _https;

    /// <summary>只借用本次HTTPS请求存活期间的真实TLS客户端叶，不从UA正文或HTTP头推断。</summary>
    private readonly ReadOnlyMemory<byte> _httpsClientCertificate;

    /// <summary>单次WebApi请求独占协商结果，不在共享监听器上切换JSON响应规则。</summary>
    private readonly UaJsonEncodingOptions? _httpJsonOptions;

    /// <summary>只借用当前HTTPS请求内的真实来源及上游认证回调，不在Session之间保存HTTP上下文。</summary>
    private readonly UaHttpsRequestContext _httpsRequestContext;

    /// <summary>无会话请求独占的授权证明，不写入服务器Session目录或任何订阅所有者。</summary>
    private UaAuthorizationContext? _sessionlessAuthorization;

    /// <summary>异步业务及发送前重新检查原凭据到期，不能把一次验证结果无限延长。</summary>
    private UaSessionlessIdentity? _sessionlessIdentity;

    /// <summary>只有成功取得预算才在最终退出时归还，包括认证失败、业务取消和响应失败。</summary>
    private bool _sessionlessAdmitted;

    /// <summary>跨await固定原请求的Session、授权和响应预算，并发业务不能交换同通道的会话上下文。</summary>
    private readonly AsyncLocal<UaServerRequest?> _currentRequest = new();
    /// <summary>无会话请求保持空值，普通服务只借用原请求已经选择的Session。</summary>
    private UaServerSession? RequestSession => _currentRequest.Value?.Session;

    /// <summary>应用签名可由UASC或显式mTLS身份承担，HTTPS不会安装任何虚假UASC密钥或Token。</summary>
    private bool HasApplicationProof => _secure?.IsProtected == true || _https?.RequiresClientCertificate == true && _identity != null;

    /// <summary>
    /// 仅TCP连接拥有UASC状态；HTTPS请求使用其TLS应用证明。
    /// </summary>
    private readonly UaSecureConversation? _secure;

    /// <summary>
    /// 确保响应序号按实际发送次序分配。
    /// </summary>
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>
    /// 连接关闭及服务取消的根令牌。
    /// </summary>
    private readonly CancellationTokenSource _closed;

    /// <summary>
    /// 保护请求登记、连接退场与浏览续点。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 有界服务操作集合，用于取消和停止时排空。
    /// </summary>
    private readonly Dictionary<uint, UaServerRequest> _requests = new();

    /// <summary>单个HTTPS上下文只拥有一个服务请求，跨请求取消直接读取其生命周期对象，避免按会话锁交叉取得连接锁。</summary>
    private UaServerRequest? _httpsRequest;

    /// <summary>
    /// 当前TCP连接的会话引用索引；新绑定清理已退休或迁移的旧引用，全局目录仍拥有实际生命周期。
    /// </summary>
    private readonly Dictionary<UaNodeId, UaServerSession>? _boundSessions;

    /// <summary>
    /// 连接请求锁之后才取得会话锁；恢复只更新逻辑会话，不取得旧连接锁，避免交叉迁移死锁。
    /// </summary>
    private object SessionGate => RequestSession?.Gate ?? _gate;

    /// <summary>
    /// 业务代码在已固定会话锁内借用当前授权代次，异步方法在挂起前固定自己的引用。
    /// </summary>
    private UaAuthorizationContext? Authorization => _currentRequest.Value?.SessionlessAuthorization ?? RequestSession?.Authorization ?? _sessionlessAuthorization;

    /// <summary>
    /// 认证后用户键用于订阅和历史审计，不从请求字段推断所有权。
    /// </summary>
    private UaSubscriptionOwner SubscriptionOwner => RequestSession?.Owner ?? default;

    /// <summary>
    /// 传输协商必须先于任何 UASC 服务。
    /// </summary>
    private bool _helloReceived;

    /// <summary>HEL 选择的逻辑地址用于端点描述和授权匹配，反向连接尚未收到 HEL 时使用主地址。</summary>
    private Uri? _endpoint;

    /// <summary>
    /// HEL 协商后的当前连接接收上限，不能只依赖设备适配器较大的本地能力。
    /// </summary>
    private int _receiveChunkLength = UaTcpHeader.DefaultMaximumChunkLength;

    /// <summary>
    /// HEL 的消息和块数预算换算成可写正文，在 Session 关闭后仍保留。
    /// </summary>
    private UaEncodingLimits _channelResponseLimits = UaEncodingLimits.Default;

    /// <summary>
    /// 初始安全头认证的对端链；后续 OPN 与会话均绑定同一叶身份。
    /// </summary>
    private UaCertificateChain? _peerIdentity;

    /// <summary>
    /// 初始 SAN 中唯一的客户端应用 URI，不能由后续会话描述替换。
    /// </summary>
    private string? _peerApplicationUri;

    /// <summary>
    /// 当前物理连接固定的模式，安全监听器上的 None 仅用于发现。
    /// </summary>
    private MessageSecurityMode _channelMode = MessageSecurityMode.None;

    /// <summary>
    /// 对端上一轮通道 nonce，用于拒绝重用，关闭时清除。
    /// </summary>
    private byte[]? _channelClientNonce;

    /// <summary>
    /// 原始 HEL 块数预算在安装安全头后重新折算，避免明文容量导致超限发送。
    /// </summary>
    private uint _maximumResponseChunks;

    /// <summary>
    /// 停止后拒绝新增请求。
    /// </summary>
    private bool _stopping;

    /// <summary>
    /// 连接关闭的取消回调在锁外异步执行，停止流程最终观察其完成状态。
    /// </summary>
    private Task? _closeCancellation;

    /// <summary>
    /// 固定物理连接及服务器资源拥有者。
    /// </summary>
    internal UaServerConnection(UaServer server, IClientChannel channel)
    {
        _server = server;
        _channel = channel;
        _secure = new(server.Limits, server.MaximumMessageChunks);
        _receiveChunkLength = server.MaximumChunkLength;
        _channelResponseLimits = server.Limits;
        _nodeIdTextCache = new();
        _closed = new();
        _boundSessions = new();
    }

    /// <summary>HTTPS上下文只活到一次请求响应结束，不拥有HTTP连接，也不安装虚假的UASC状态。</summary>
    internal UaServerConnection(UaServer server, UaHttpsServerTransport https, ReadOnlyMemory<byte> tlsClientCertificate,
        CancellationToken cancellationToken, UaJsonEncodingOptions? jsonOptions = null, UaHttpsRequestContext requestContext = default)
    {
        _server = server;
        _https = https;
        _httpsClientCertificate = tlsClientCertificate;
        _httpJsonOptions = jsonOptions;
        _httpsRequestContext = requestContext;
        _closed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _channelResponseLimits = https.Options.Limits;
    }

    /// <summary>已完整解码的HTTPS请求共用原服务分派，按逻辑Session恢复上下文并在真实响应发送后完成。</summary>
    internal Task ProcessServiceAsync(IUaServiceRequest request, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeResponse)
    {
        lock (_gate)
        {
            if (_stopping) throw new UaException(UaStatusCodes.BadConnectionClosed, "The HTTPS request context is stopping.");
            var state = new UaServerRequest(request.RequestHeader.RequestHandle, _closed.Token,
                request is PublishRequest ? null : request.RequestHeader.TimeoutHint, request.RequestHeader.AuthenticationToken);
            var requestId = request.RequestHeader.RequestHandle;
            _requests.Add(requestId, state);
            Volatile.Write(ref _httpsRequest, state);
            return state.Completion = ExecuteRequestAsync(requestId, request, state, writeResponse);
        }
    }

    /// <summary>
    /// 处理完整传输帧；业务请求登记后独立运行，Publish 不会堵塞接收管线。
    /// </summary>
    internal async ValueTask ProcessFrameAsync(UaTcpMessage frame)
    {
        if (_helloReceived && frame.Header.Length > _receiveChunkLength)
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk exceeds the negotiated receive buffer.");
        }

        if (frame.Header.Type == UaTcpMessageType.Hello)
        {
            await ProcessHelloAsync(frame).ConfigureAwait(false);
            return;
        }
        if (!_helloReceived || frame.Header.Type is not (UaTcpMessageType.Open or UaTcpMessageType.Message or UaTcpMessageType.Close))
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA HEL is required before secure channel messages.");
        if (frame.Header.Type == UaTcpMessageType.Open && _secure!.ChannelId == 0)
            SelectInitialSecurity(frame);
        uint requestId;
        IUaServiceRequest request;
        var receiveBuffer = frame.Header.Type != UaTcpMessageType.Open && _secure!.UsesEncryptedMessages
            ? UaMessageEncoding.RentEncodingBuffer() : null;
        try
        {
            using var secure = _secure!.DecodeBorrowedChunk(frame, receiveBuffer);
            if (secure.Abort != null || secure.Body == null && secure.Segments == null)
                return;
            requestId = secure.RequestId;
            request = secure.Segments is { } segments
                ? DecodeRequest(segments, _server.Limits, _nodeIdTextCache)
                : DecodeRequest(secure.Body!.Value.Span, _server.Limits, _nodeIdTextCache);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(receiveBuffer);
        }
        if (frame.Header.Type == UaTcpMessageType.Open)
        {
            if (request is not OpenSecureChannelRequest open)
                throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Expected OpenSecureChannel request.");
            await OpenChannelAsync(open, requestId).ConfigureAwait(false);
            return;
        }
        if (frame.Header.Type == UaTcpMessageType.Close)
        {
            Cancel();
            await _channel!.CloseTransportAsync("UA secure channel closed.").ConfigureAwait(false);
            return;
        }
        lock (_gate)
        {
            if (_stopping)
                throw new UaException(UaStatusCodes.BadSecureChannelClosed, "UA connection is stopping.");
            if (_requests.Count >= 128 || _requests.ContainsKey(requestId))
                throw new UaException(UaStatusCodes.BadTooManyOperations, "Too many or duplicate UA service requests.");
            var state = new UaServerRequest(request.RequestHeader.RequestHandle, _closed.Token,
                request is PublishRequest ? null : request.RequestHeader.TimeoutHint, request.RequestHeader.AuthenticationToken);
            _requests.Add(requestId, state);
            state.Completion = ExecuteRequestAsync(requestId, request, state);
        }
    }

    /// <summary>
    /// 解析服务类型与完整正文，未知或非请求模型不能进入业务分派。
    /// </summary>
    internal static IUaServiceRequest DecodeRequest(ReadOnlySpan<byte> body, UaEncodingLimits? limits = null, UaDecodedTextCache? cache = null)
    {
        var reader = cache == null ? new UaBinaryReader(body, limits) : new UaBinaryReader(body, limits, cache);
        return DecodeRequest(ref reader);
    }

    /// <summary>稳定分段只在同步解码期间借用，扩展正文和可变字段立即取得独立存储供异步服务使用。</summary>
    internal static IUaServiceRequest DecodeRequest(ReadOnlySequence<byte> body, UaEncodingLimits? limits = null, UaDecodedTextCache? cache = null)
    {
        var reader = new UaBinaryReader(body, limits, cache, deferExtensionBodies: false);
        return DecodeRequest(ref reader);
    }

    /// <summary>连续和分段请求共用服务类型与尾随数据校验，不让未知模型进入业务分派。</summary>
    private static IUaServiceRequest DecodeRequest(ref UaBinaryReader reader)
    {
        var id = reader.ReadNodeId();
        if (id.Kind != 0 || id.NamespaceIndex != 0 || UaProtocolCodec.Decode(id.NumericIdentifier, ref reader) is not IUaServiceRequest request)
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "Unknown UA service request encoding.");
        reader.EnsureEnd();
        return request;
    }

    /// <summary>
    /// 验证 HEL 缓冲配额并写回 ACK，重复 HEL 明确拒绝。
    /// </summary>
    private async ValueTask ProcessHelloAsync(UaTcpMessage frame)
    {
        if (_helloReceived)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Duplicate UA HEL message.");
        var reader = new UaBinaryReader(frame.Content.Span[8..], _server.Limits);
        var version = reader.ReadUInt32();
        var receiveSize = reader.ReadUInt32();
        var sendSize = reader.ReadUInt32();
        var maximumMessage = reader.ReadUInt32();
        var maximumChunks = reader.ReadUInt32();
        var endpoint = reader.ReadString();
        reader.EnsureEnd();
        if (version != 0 || receiveSize < UaTcpHeader.MinimumChunkLength || sendSize < UaTcpHeader.MinimumChunkLength
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (_server.TransportProfileUri == UaWebSocketProfiles.UacpTransport
                ? uri.Scheme is not ("wss" or "opc.wss") : uri.Scheme != "opc.tcp"))
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "Invalid UA HEL parameters.");
        _endpoint = _server.SelectEndpoint(uri);
        _receiveChunkLength = (int)Math.Min((uint)_server.MaximumChunkLength, sendSize);
        _secure!.SendChunkLength = (int)Math.Min((uint)_server.MaximumChunkLength, receiveSize);
        _maximumResponseChunks = maximumChunks;
        if (maximumMessage != 0)
            _secure.MaximumMessageLength = (int)Math.Min((uint)_secure.MaximumMessageLength, maximumMessage);
        var maximumBody = _secure.MaximumMessageLength;
        if (maximumChunks != 0)
        {
            maximumBody = (int)Math.Min(maximumBody, (long)_secure.PayloadCapacity(UaTcpMessageType.Message) * maximumChunks);
        }

        _channelResponseLimits = ResponseLimits(maximumBody);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, _server.Limits);
        writer.WriteUInt32(0);
        writer.WriteUInt32((uint)_receiveChunkLength);
        writer.WriteUInt32((uint)_secure.SendChunkLength);
        writer.WriteUInt32((uint)_server.Limits.MaxMessageLength);
        writer.WriteUInt32((uint)_server.MaximumMessageChunks);
        var bytes = new byte[28];
        new UaTcpHeader(UaTcpMessageType.Acknowledge, (byte)'F', bytes.Length).Write(bytes);
        buffer.WrittenSpan.CopyTo(bytes.AsSpan(8));
        _helloReceived = true;
        await _server.SendOwnedFrameAsync(_channel!, bytes, _closed.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 首次 OPN 固定实际策略与完整证书身份，None 发现连接不继承安全业务权限。
    /// </summary>
    private void SelectInitialSecurity(UaTcpMessage frame)
    {
        var header = frame.Content.Span[UaSecureConversation.BaseHeaderLength..];
        var reader = new UaBinaryReader(header[..Math.Min(header.Length, _server.Limits.MaxMessageLength)], _server.Limits);
        var policy = reader.ReadString();
        if (policy == UaSecurityPolicies.None)
            return;
        if (policy == null || _server.Security == null)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The requested secure channel policy is not configured.");
        var identity = _server.CopyIdentity(policy);
        UaCertificateChain? peer = null;
        UaMessageProtection? protection = null;
        try
        {
            peer = UaCertificateChain.Read(reader.ReadByteString());
            var applicationUri = peer.ReadApplicationUri();
            var validator = _server.CertificateValidator;
            try { validator.ValidateChain(peer.Encoded, applicationUri, securityPolicyUri: identity.Policy.Uri); }
            catch (UaException) { _server.Configuration?.RecordRejected(peer.Certificate.RawDataMemory.Span); throw; }
            protection = identity.Policy.CreateProtection(_server.Security.SecurityMode, identity.Certificate,
                peer.Certificate, identity.Encoded, peer.Encoded);
            _secure!.ConfigureProtection(protection);
            protection = null;
            _identity = identity;
            _peerIdentity = peer;
            _peerApplicationUri = applicationUri;
            Volatile.Write(ref _validatedTrust, validator);
            _server.SecurityEstablished(_channel!, this);
            _channelMode = _server.Security.SecurityMode;
            if (_maximumResponseChunks != 0)
            {
                _channelResponseLimits = ResponseLimits((int)Math.Min(_secure!.MaximumMessageLength,
                    (long)_secure.PayloadCapacity(UaTcpMessageType.Message) * _maximumResponseChunks));
            }
        }
        catch
        {
            identity.Dispose();
            protection?.Dispose();
            peer?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 认证 OPN 参数和新鲜 nonce，并在发送许可内发布独立 Token 代次及握手响应。
    /// </summary>
    private async ValueTask OpenChannelAsync(OpenSecureChannelRequest request, uint requestId)
    {
        if (request.SecurityMode != _channelMode || request.ClientProtocolVersion != 0 ||
            _secure!.ChannelId == 0 && request.RequestType != SecurityTokenRequestType.Issue ||
            _secure.ChannelId != 0 && request.RequestType != SecurityTokenRequestType.Renew)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "Invalid UA secure channel opening parameters.");
        if (_secure.ChannelId == 0)
            _secure.ChannelId = _server.NextChannelId();
        if (_secure.IsProtected)
        {
            _identity!.Policy.ValidateChannelNonce(request.ClientNonce, _channelClientNonce);
        }
        var tokenId = _secure.TokenId == uint.MaxValue ? 1 : _secure.TokenId + 1;
        var lifetime = Math.Clamp(request.RequestedLifetime, 10000u, 3600000u);
        var created = _server.TimeProvider.GetTimestamp();
        var serverNonce = _secure.CreateNonce();
        var response = new OpenSecureChannelResponse
        {
            ResponseHeader = Header(request.RequestHeader.RequestHandle),
            SecurityToken = new ChannelSecurityToken
            {
                ChannelId = _secure.ChannelId,
                TokenId = tokenId,
                CreatedAt = _server.TimeProvider.GetUtcNow().UtcDateTime,
                RevisedLifetime = lifetime
            },
            ServerNonce = serverNonce
        };
        try
        {
            await SendResponseAsync(UaTcpMessageType.Open, requestId, response, _closed.Token, () =>
                _secure.InstallToken(tokenId, lifetime, request.ClientNonce, serverNonce, false, _server.TimeProvider, created)).ConfigureAwait(false);
            if (_channelClientNonce != null)
                CryptographicOperations.ZeroMemory(_channelClientNonce);
            _channelClientNonce = request.ClientNonce?.AsSpan().ToArray();
        }
        finally
        {
            if (serverNonce != null)
                CryptographicOperations.ZeroMemory(serverNonce);
        }
    }

    /// <summary>
    /// 执行并记录一个已登记服务；所有异常均转换为故障响应或连接关闭结果。
    /// </summary>
    /// <remarks>常规请求结束时由异步方法恢复调用者上下文；会话外请求与传输故障在退场前显式清除上下文。</remarks>
    private async Task ExecuteRequestAsync(uint requestId, IUaServiceRequest request, UaServerRequest state,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? writeResponse = null)
    {
        Exception? transportFailure = null;
        CallResponse? deferredCall = null;
        UaPooledReadResponse? pooledRead = null;
        UaAuthorizationContext? authorization = null;
        UaTcpSessionlessRuntime? tcpSessionless = null;
        var authenticated = request is not (FindServersRequest or FindServersOnNetworkRequest or GetEndpointsRequest
            or RegisterServerRequest or RegisterServer2Request or CreateSessionRequest or ActivateSessionRequest or CloseSessionRequest);
        var credential = state.AuthenticationToken;
        _currentRequest.Value = state;
        state.ResponseLimits = _channelResponseLimits;
        if (request is not CreateSessionRequest && !credential.IsNull)
        {
            UaServerSession? selected = null;
            if (_boundSessions?.TryGetValue(credential, out selected) != true)
                try { selected = _server.FindSession(credential); }
                catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionIdInvalid) { }
            state.Session = selected;
            if (selected != null) state.ResponseLimits = selected.ResponseLimits;
        }
        var isTcpSessionless = authenticated && _https == null && _server.TcpSessionless != null && RequestSession == null
            && (credential.IsNull || credential.NamespaceIndex == 0 && credential.StringIdentifier != null);
        var diagnostic = _server.Diagnostics.BeginRequest(request, RequestSession);
        try
        {
            IUaServiceResponse response;
            try
            {
                if (isTcpSessionless)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    _server.TcpSessionless!.Enter(this);
                    tcpSessionless = _server.TcpSessionless;
                    await InitializeTcpSessionlessAsync(request, state, tcpSessionless.Options).ConfigureAwait(false);
                }
                if (authenticated && RequestSession == null && _https?.Options.Sessionless != null)
                    await InitializeSessionlessAsync(request, state.Cancellation.Token).ConfigureAwait(false);
                ValueTask<IUaServiceResponse> operation;
                lock (_gate)
                {
                    if (_https?.RequiresClientCertificate == true && request is CreateSessionRequest or ActivateSessionRequest)
                        InitializeHttpsIdentity(request);
                    if (request is CreateSessionRequest or ActivateSessionRequest)
                        operation = UaServiceDispatcher.DispatchAsync(this, request, state.Cancellation.Token);
                    else lock (SessionGate)
                    {
                        if (authenticated) ValidateSession(request.RequestHeader);
                        authorization = Authorization;
                        operation = UaServiceDispatcher.DispatchAsync(this, request, state.Cancellation.Token);
                    }
                }
                response = await operation.ConfigureAwait(false);
                pooledRead = response as UaPooledReadResponse;
                deferredCall = response as CallResponse;
                try { _server.Diagnostics.SynchronizeSubscriptions(); }
                catch
                {
                    if (response is CreateSubscriptionResponse created)
                    {
                        _server.Subscriptions.Delete(new DeleteSubscriptionsRequest { RequestHeader = request.RequestHeader, SubscriptionIds = new[] { created.SubscriptionId } });
                        _server.Diagnostics.SynchronizeSubscriptions();
                    }
                    throw;
                }
                if (authenticated)
                    lock (_gate)
                    {
                        lock (SessionGate)
                        {
                            ValidateSession(request.RequestHeader, refreshActivity: false);
                            if (!ReferenceEquals(authorization, Authorization))
                                throw new UaException(UaStatusCodes.BadSessionNotActivated, "The session identity changed while the operation was running.");
                        }
                    }
                response.ResponseHeader ??= Header(request.RequestHeader.RequestHandle);
                response.ResponseHeader.RequestHandle = request.RequestHeader.RequestHandle;
                response.ResponseHeader.Timestamp = _server.TimeProvider.GetUtcNow().UtcDateTime;
            }
            catch (Exception exception)
            {
                var status = exception is UaException ua ? ua.StatusCode : exception is OperationCanceledException ? UaStatusCodes.BadRequestCancelledByClient : UaStatusCodes.BadUnexpectedError;
                response = new ServiceFault { ResponseHeader = Header(request.RequestHeader.RequestHandle, status) };
            }
            await SendResponseAsync(UaTcpMessageType.Message, requestId, response, _closed.Token,
                authorization: authenticated ? authorization : null, request: request, diagnostic: diagnostic.Session, collect: diagnostic.Collect,
                writeResponse: writeResponse).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            transportFailure = exception;
        }
        finally
        {
            if (_https == null && _channelMode == MessageSecurityMode.None && request is ActivateSessionRequest activation
                && activation.UserIdentityToken.EncodingId == new UaNodeId(UaBinaryEncodingIds.UserNameIdentityToken)
                && activation.UserIdentityToken.Body is { } identityBody)
                CryptographicOperations.ZeroMemory(identityBody);
            pooledRead?.Dispose();
            deferredCall?.DeferredResponse?.Complete(deferredCall.Results, false);
            state.SessionlessAuthorization?.Retire(); state.SessionlessAuthorization = null; state.SessionlessIdentity = null;
            if (transportFailure != null || tcpSessionless != null || _sessionlessAdmitted)
                _currentRequest.Value = null;
            tcpSessionless?.Exit(this);
            _sessionlessAuthorization?.Retire();
            _sessionlessAuthorization = null;
            _sessionlessIdentity = null;
            if (_sessionlessAdmitted)
            {
                _https!.ExitSessionless(_httpsRequestContext.PeerAddress ?? string.Empty);
                _sessionlessAdmitted = false;
            }
            if (writeResponse != null) Volatile.Write(ref _httpsRequest, null);
            lock (_gate)
            {
                _requests.Remove(requestId);
                if (_boundSessions?.TryGetValue(state.AuthenticationToken, out var session) == true
                    && (session.Retired || !ReferenceEquals(session.Connection, this)))
                    _boundSessions.Remove(state.AuthenticationToken);
            }
            await state.DisposeAsync().ConfigureAwait(false);
        }
        if (transportFailure != null)
        {
            if (writeResponse != null) ExceptionDispatchInfo.Capture(transportFailure).Throw();
            if (!_closed.IsCancellationRequested)
                await _channel!.CloseTransportAsync(transportFailure.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 正文在有界编码内固定，错误结果转为故障后才取得发送许可，不提交半条失败响应。
    /// </summary>
    private async ValueTask SendResponseAsync(UaTcpMessageType type, uint requestId, IUaServiceResponse response,
        CancellationToken cancellationToken, Action? beforeSend = null, UaAuthorizationContext? authorization = null, IUaServiceRequest? request = null,
        UaSessionDiagnostics? diagnostic = null, bool collect = false,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? writeResponse = null)
    {
        var limits = _currentRequest.Value?.ResponseLimits ?? _channelResponseLimits;
        var serviceStatus = response.ResponseHeader.ServiceResult;
        ByteBlock? buffer = null;
        byte[]? httpBody = null;
        ReadOnlyMemory<byte> body;
        var entered = false;
        try
        {
            try
            {
                if (_https == null)
                {
                    buffer = UaMessageEncoding.EncodeMessageBuffer(response, limits);
                    body = buffer.Memory;
                }
                else
                {
                    httpBody = _https.EncodeResponse(response, limits, _httpJsonOptions);
                    body = httpBody;
                }
            }
            catch (Exception exception) when (exception is EncoderFallbackException
                or UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded or UaStatusCodes.BadEncodingError })
            {
                var status = exception is UaException { StatusCode: UaStatusCodes.BadEncodingLimitsExceeded }
                    ? UaStatusCodes.BadResponseTooLarge : UaStatusCodes.BadEncodingError;
                serviceStatus = status;
                var fault = new ServiceFault
                {
                    ResponseHeader = Header(response.ResponseHeader.RequestHandle, status)
                };
                if (_https == null)
                {
                    buffer = UaMessageEncoding.EncodeMessageBuffer(fault, limits);
                    body = buffer.Memory;
                }
                else
                {
                    httpBody = _https.EncodeResponse(fault, limits, _httpJsonOptions);
                    body = httpBody;
                }
            }
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            try
            {
                if (authorization != null && response is not ServiceFault)
                    lock (_gate)
                    {
                        lock (SessionGate)
                        {
                            ValidateSession(request!.RequestHeader, refreshActivity: false);
                            if (!ReferenceEquals(authorization, Authorization))
                                throw new UaException(UaStatusCodes.BadSessionNotActivated, "The session identity changed before the response could be sent.");
                        }
                    }
            }
            catch (UaException error)
            {
                UaMessageEncoding.ReturnEncodingBuffer(buffer);
                buffer = null;
                if (httpBody != null)
                {
                    httpBody.AsSpan().Clear();
                    httpBody = null;
                }
                body = default;
                serviceStatus = error.StatusCode;
                response = new ServiceFault { ResponseHeader = Header(response.ResponseHeader.RequestHandle, serviceStatus) };
                if (_https == null)
                {
                    buffer = UaMessageEncoding.EncodeMessageBuffer(response, limits);
                    body = buffer.Memory;
                }
                else
                {
                    httpBody = _https.EncodeResponse(response, limits, _httpJsonOptions);
                    body = httpBody;
                }
            }
            var capacity = writeResponse == null ? _secure!.PayloadCapacity(type) : body.Length;
            if (body.Length > 0 && capacity == 0 || type == UaTcpMessageType.Open && body.Length > capacity)
                throw new UaException(UaStatusCodes.BadResponseTooLarge, "UA response cannot fit the negotiated chunk buffer.");
            if (request != null)
            {
                _server.Diagnostics.RequestCompleted(request, serviceStatus);
                diagnostic?.Complete(request, serviceStatus, collect);
            }
            beforeSend?.Invoke();
            if (writeResponse != null)
            {
                await writeResponse(body, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                var bodyLength = body.Length;
                var reuseBody = buffer != null && bodyLength <= capacity && (type != UaTcpMessageType.Open || !_secure!.IsProtected);
                if (reuseBody) body = default;
                using var frameBuffer = reuseBody || type == UaTcpMessageType.Open && _secure!.IsProtected ? null : UaMessageEncoding.CreateBuffer();
                for (var offset = 0; offset < bodyLength;)
                {
                    var length = Math.Min(capacity, bodyLength - offset);
                    var frame = reuseBody ? _secure!.EncodeSingleChunk(type, requestId, buffer!)
                        : _secure!.EncodeBorrowedChunk(type, offset + length == bodyLength ? (byte)'F' : (byte)'C', requestId, body.Span.Slice(offset, length), frameBuffer);
                    await _server.SendOwnedFrameAsync(_channel!, frame, cancellationToken).ConfigureAwait(false);
                    offset += length;
                }
            }
            if (response is CallResponse call) call.DeferredResponse?.Complete(call.Results, serviceStatus == UaStatusCodes.Good);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
            if (httpBody != null) httpBody.AsSpan().Clear();
            if (entered) _sendGate.Release();
        }
    }

    /// <summary>
    /// 仅在协商和 Session 配置改变时建立配额快照，不按每次请求申请限额对象。
    /// </summary>
    private UaEncodingLimits ResponseLimits(int maximum)
    {
        if (maximum < UaEncodingLimits.MinimumMessageLength)
        {
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA receive quota cannot contain a service response.");
        }

        var defaults = _https?.Options.Limits ?? _server.Limits;
        return maximum == defaults.MaxMessageLength ? defaults : new UaEncodingLimits(maximum,
            Math.Min(maximum, defaults.MaxByteStringLength), defaults.MaxArrayLength, defaults.MaxDepth);
    }

    /// <summary>
    /// 使用单调时间与实际通道绑定检查会话，知道认证 Token 不能代替成功的跨通道激活。
    /// </summary>
    private void ValidateSession(RequestHeader header, bool requireActivated = true, bool refreshActivity = true)
    {
        lock (SessionGate)
        {
            if (_currentRequest.Value is { SessionlessAuthorization: not null } stateless)
            {
                if (stateless.SessionlessIdentity != null && _server.TimeProvider.GetUtcNow() >= stateless.SessionlessIdentity.ExpiresAt)
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The TCP sessionless credentials have expired.");
                return;
            }
            if (_sessionlessAuthorization != null)
            {
                if (_sessionlessIdentity != null && _server.TimeProvider.GetUtcNow() >= _sessionlessIdentity.ExpiresAt)
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The sessionless user credentials have expired.");
                return;
            }
            var session = RequestSession;
            if (session == null || header.AuthenticationToken != session.AuthenticationToken)
                throw new UaException(UaStatusCodes.BadSessionIdInvalid, "Invalid UA session authentication token.");
            if (session.Retired || session.IsExpired(_server.TimeProvider))
            {
                ClearSession(timeout: !session.Retired);
                throw new UaException(UaStatusCodes.BadSessionClosed, "UA session has expired.");
            }
            if (!IsSessionBound(session))
                throw new UaException(UaStatusCodes.BadSecureChannelIdInvalid, "The session is bound to another secure channel.");
            ValidateHttpsBinding(session);
            if (requireActivated && !session.Activated)
                throw new UaException(UaStatusCodes.BadSessionNotActivated, "UA session is not activated.");
            if (requireActivated && session.CredentialsExpiryUtc != DateTime.MaxValue && _server.TimeProvider.GetUtcNow().UtcDateTime > session.CredentialsExpiryUtc)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The session user credentials have expired; activate a valid identity or close the session.");
            if (requireActivated && session.Authorization?.CertificateUser?.Check() is { } userStatus && userStatus != UaStatusCodes.Good)
                throw new UaException(userStatus, "The session user certificate is no longer trusted; activate a valid identity or close the session.");
            if (refreshActivity)
            {
                session.LastActivity = _server.TimeProvider.GetTimestamp();
                if (_server.Diagnostics.Enabled) session.Diagnostics?.Contact();
            }
        }
    }

    /// <summary>无会话主体在实际UASC保护和原请求期限内认证，服务与权限继续使用源生成分派及AddressSpace。</summary>
    private async ValueTask InitializeTcpSessionlessAsync(IUaServiceRequest request, UaServerRequest state, UaTcpSessionlessOptions options)
    {
        if (!UaTcpSessionlessTransport.IsAllowed(request)) throw new UaException(UaStatusCodes.BadServiceUnsupported, "The UA service requires a session.");
        var token = state.AuthenticationToken; var cancellation = state.Cancellation.Token; UaSessionlessIdentity? identity = null;
        if (!token.IsNull)
        {
            if (_channelMode != MessageSecurityMode.SignAndEncrypt) throw new UaException(UaStatusCodes.BadSecurityModeInsufficient, "An access token requires an encrypted secure channel.");
            if (string.IsNullOrEmpty(token.StringIdentifier) || token.StringIdentifier.Length > UaSessionlessOptions.MaximumAccessTokenLength || options.ValidateAccessToken == null)
                throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The TCP sessionless access token is not accepted.");
            try
            {
                identity = await options.ValidateAccessToken(token.StringIdentifier, cancellation).ConfigureAwait(false)
                ?? throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The TCP sessionless access token was rejected.");
            }
            catch (Exception error) when (error is not (UaException or OperationCanceledException))
            { throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The TCP sessionless identity provider failed.", error); }
        }
        else
        {
            if (!options.AllowAnonymous) throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The TCP sessionless request requires an access token.");
            if (_server.Security != null && !HasApplicationProof) throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The endpoint requires an authenticated application channel.");
        }
        cancellation.ThrowIfCancellationRequested();
        if (identity != null && _server.TimeProvider.GetUtcNow() >= identity.ExpiresAt)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The TCP sessionless credentials have expired.");
        state.SessionlessIdentity = identity;
        state.SessionlessAuthorization = new(_server.AddressSpace, _server.AuthorizationPolicy,
            new(identity?.TokenType ?? UserTokenType.Anonymous, identity?.Subject, null, default), _channelMode, _server.TimeProvider,
            identity?.ExpiresAt.UtcDateTime ?? DateTime.MaxValue, new(new EndpointType
            {
                EndpointUrl = (_endpoint ?? _server.Endpoint)!.AbsoluteUri,
                SecurityMode = _channelMode,
                SecurityPolicyUri = _identity?.Policy.Uri ?? UaSecurityPolicies.None,
                TransportProfileUri = _server.TransportProfileUri
            }, false, null));
    }

    /// <summary>只对规范允许的无会话服务验证凭据，不将失效Session令牌、未知标识或错误上游证明降级为匿名。</summary>
    private async ValueTask InitializeSessionlessAsync(IUaServiceRequest request, CancellationToken cancellationToken)
    {
        var token = request.RequestHeader.AuthenticationToken;
        if (!token.IsNull && (token.NamespaceIndex != 0 || string.IsNullOrEmpty(token.StringIdentifier)))
            throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The token does not identify a session or a sessionless access token.");
        if (request is not (ReadRequest or WriteRequest or HistoryReadRequest or HistoryUpdateRequest or CallRequest
            or BrowseRequest or BrowseNextRequest or TranslateBrowsePathsToNodeIdsRequest
            or AddNodesRequest or AddReferencesRequest or DeleteNodesRequest or DeleteReferencesRequest or QueryFirstRequest or QueryNextRequest))
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "The UA service requires a session.");
        var options = _https!.Options.Sessionless!;
        _https.EnterSessionless(_httpsRequestContext.PeerAddress ?? string.Empty);
        _sessionlessAdmitted = true;
        UaSessionlessIdentity? identity;
        try
        {
            identity = _httpsRequestContext.ResolveIdentity == null ? null
                : await _httpsRequestContext.ResolveIdentity(cancellationToken).ConfigureAwait(false);
            if (!token.IsNull)
            {
                var accessToken = token.StringIdentifier!;
                if (accessToken.Length > UaSessionlessOptions.MaximumAccessTokenLength || options.ValidateAccessToken == null)
                    throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The sessionless access token is not accepted.");
                var validated = await options.ValidateAccessToken(accessToken, cancellationToken).ConfigureAwait(false)
                    ?? throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The sessionless access token was rejected.");
                if (identity != null && (identity.TokenType != validated.TokenType
                    || !string.Equals(identity.Subject, validated.Subject, StringComparison.Ordinal)))
                    throw new UaException(UaStatusCodes.BadIdentityChangeNotSupported, "The upstream identity does not match the access token identity.");
                if (identity == null || validated.ExpiresAt < identity.ExpiresAt) identity = validated;
            }
        }
        catch (Exception error) when (error is not (UaException or OperationCanceledException))
        { throw new UaException(UaStatusCodes.BadIdentityTokenRejected, "The sessionless identity provider failed.", error); }
        cancellationToken.ThrowIfCancellationRequested();
        if (identity == null && (!options.AllowAnonymous || !_https.Options.AllowAnonymous))
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The sessionless request requires an authenticated identity.");
        if (identity != null && _server.TimeProvider.GetUtcNow() >= identity.ExpiresAt)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The sessionless user credentials have expired.");
        if (_https.RequiresClientCertificate)
        {
            if (_httpsClientCertificate.IsEmpty)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The sessionless endpoint requires a TLS client certificate.");
            using var peer = UaCertificateChain.Read(_httpsClientCertificate);
            _server.CertificateValidator.ValidateChain(_httpsClientCertificate, peer.ReadApplicationUri(),
                securityPolicyUri: _server.Security!.SecurityPolicyUri);
        }
        _sessionlessIdentity = identity;
        _sessionlessAuthorization = new(_server.AddressSpace, _server.AuthorizationPolicy,
            new(identity?.TokenType ?? UserTokenType.Anonymous, identity?.Subject, null, default),
            MessageSecurityMode.SignAndEncrypt, _server.TimeProvider, identity?.ExpiresAt.UtcDateTime ?? DateTime.MaxValue,
            new(new EndpointType
            {
                EndpointUrl = _https.Endpoint.AbsoluteUri,
                SecurityMode = _https.RequiresClientCertificate
                ? _server.Security!.SecurityMode : MessageSecurityMode.None,
                SecurityPolicyUri = _https.RequiresClientCertificate ? _server.Security!.SecurityPolicyUri : UaSecurityPolicies.None,
                TransportProfileUri = _https.ProfileUri
            }, false, null));
    }

    /// <summary>HTTPS按监听入口绑定逻辑Session，TCP仍要求原物理安全通道；两种身份不能相互替代。</summary>
    private bool IsSessionBound(UaServerSession session)
        => _https == null ? session.HttpsTransport == null && ReferenceEquals(session.Connection, this)
            : ReferenceEquals(session.HttpsTransport, _https);

    /// <summary>仅创建和激活需要独立应用私钥与解析叶，普通业务直接比较原会话叶而不复制私钥句柄。</summary>
    private void InitializeHttpsIdentity(IUaServiceRequest request)
    {
        if (_httpsClientCertificate.IsEmpty)
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS session requires a TLS client certificate.");
        var identity = _server.CopyIdentity();
        UaCertificateChain? peer = null;
        UaCertificateChain? tlsPeer = null;
        try
        {
            tlsPeer = UaCertificateChain.Read(_httpsClientCertificate);
            if (!tlsPeer.Certificate.RawDataMemory.Span.SequenceEqual(_httpsClientCertificate.Span))
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "The TLS client identity must contain exactly one leaf certificate.");
            if (identity.Policy.AuthenticatedEncryption)
                peer = UaCertificateChain.Read(request is CreateSessionRequest creating ? creating.ClientCertificate
                    : (RequestSession ?? _server.FindSession(request.RequestHeader.AuthenticationToken)).ClientCertificate);
            else { peer = tlsPeer; tlsPeer = null; }
            _peerApplicationUri = peer.ReadApplicationUri();
            _identity = identity;
            _peerIdentity = peer;
            _channelMode = _server.Security!.SecurityMode;
        }
        catch { identity.Dispose(); peer?.Dispose(); throw; }
        finally { tlsPeer?.Dispose(); }
    }

    /// <summary>Token不能代替真实mTLS叶；信任更新先验证原完整链，应用轮换明确退休原会话。</summary>
    private void ValidateHttpsBinding(UaServerSession session)
    {
        if (_https?.RequiresClientCertificate != true) return;
        if (_httpsClientCertificate.IsEmpty || !_httpsClientCertificate.Span.SequenceEqual(session.HttpsClientLeaf))
            throw new UaException(UaStatusCodes.BadCertificateInvalid, "The TLS client certificate does not identify the session application.");
        if (!ReferenceEquals(session.HttpsIdentityEpoch, _server.Identity?.Epoch))
        {
            _server.RetireSession(session, true, aborted: true);
            throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS application certificate changed; create a new session.");
        }
        var validator = _server.CertificateValidator;
        if (!ReferenceEquals(session.HttpsValidatedTrust, validator))
        {
            try { validator.ValidateChain(session.ClientCertificate, session.ApplicationUri!, securityPolicyUri: session.SecurityPolicyUri); }
            catch (UaException) { _server.Configuration?.RecordRejected(session.HttpsClientLeaf); throw; }
            session.HttpsValidatedTrust = validator;
        }
    }

    /// <summary>发现和创建响应使用当前实际传输的端点声明，不把HTTPS请求广告成UA TCP。</summary>
    private EndpointDescription DescribeEndpoint() => _https?.DescribeEndpoint(_identity) ?? _server.DescribeEndpoint(_identity, _endpoint);

    /// <summary>TCP使用通道摘要，HTTPS使用本次实际TLS双叶；在线轮换的增强证明不能回退到固定配置叶。</summary>
    private UaSessionSignatureData SessionProof(bool server, bool user, ReadOnlyMemory<byte> clientCertificate,
        ReadOnlyMemory<byte> serverCertificate, ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
    {
        if (_https == null) return UaSessionSignatureData.Create(_identity!.Policy, server, user, _secure!.ChannelThumbprint,
            clientCertificate, serverCertificate, clientNonce, serverNonce);
        var tlsServer = _httpsRequestContext.TlsServerCertificate;
        if (tlsServer.IsEmpty)
        {
            if (_identity!.Policy.AuthenticatedEncryption && _server.Configuration?.HttpsTrustList != null)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The online HTTPS certificate group requires the actual TLS server leaf.");
            tlsServer = _https.Options.TlsServerCertificate;
        }
        return UaSessionSignatureData.CreateHttps(_identity!.Policy, server, user, _httpsClientCertificate, tlsServer,
            clientCertificate, serverCertificate, clientNonce, serverNonce);
    }

    /// <summary>
    /// 构造带当前服务时间的响应头。
    /// </summary>
    private ResponseHeader Header(uint requestHandle, uint status = 0)
    {
        return new ResponseHeader
        {
            Timestamp = _server.TimeProvider.GetUtcNow().UtcDateTime,
            RequestHandle = requestHandle,
            ServiceResult = status
        };
    }

    /// <summary>
    /// 返回当前服务器身份，按客户端 URI 过滤。
    /// </summary>
    public ValueTask<FindServersResponse> FindServersAsync(FindServersRequest request, CancellationToken cancellationToken)
    {
        var include = request.ServerUris == null || request.ServerUris.Length == 0 || Array.IndexOf(request.ServerUris, _server.ApplicationUri) >= 0;
        var application = DescribeEndpoint().Server;
        if (_https == null) application.DiscoveryUrls = _server.GetDiscoveryUrls(_endpoint);
        return ValueTask.FromResult(new FindServersResponse { Servers = include ? new[] { application } : Array.Empty<ApplicationDescription>() });
    }

    /// <summary>
    /// 仅公布当前已可用的传输和安全配置。
    /// </summary>
    public ValueTask<GetEndpointsResponse> GetEndpointsAsync(GetEndpointsRequest request, CancellationToken cancellationToken)
    {
        var profile = _https?.ProfileUri ?? _server.TransportProfileUri;
        var include = request.ProfileUris == null || request.ProfileUris.Length == 0 || Array.IndexOf(request.ProfileUris, profile) >= 0;
        return ValueTask.FromResult(new GetEndpointsResponse
        {
            Endpoints = include
            ? _https == null ? _server.DescribeEndpoints(requestedEndpoint: _endpoint) : new[] { _https.DescribeEndpoint(_identity) }
            : Array.Empty<EndpointDescription>()
        });
    }

    /// <summary>
    /// 创建未激活会话和不可预测认证标识；None端点的独立证书用户保留服务器公共链和对应挑战长度，不生成应用证明。
    /// </summary>
    /// <remarks>创建冷路径回收本连接已到期绑定；此时未持有其它会话锁，存活会话继续保留各自认证和资源。</remarks>
    public ValueTask<CreateSessionResponse> CreateSessionAsync(CreateSessionRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_https == null && _server.Security != null && !_secure!.IsProtected)
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An authenticated secure channel is required to create a session.");
            if (_boundSessions != null)
                foreach (var existing in _boundSessions.Values)
                    lock (existing.Gate)
                        if (!existing.Retired && ReferenceEquals(existing.Connection, this) && existing.IsExpired(_server.TimeProvider))
                            _server.RetireSession(existing, true, timeout: true);
            var limits = request.MaxResponseMessageSize == 0 ? _channelResponseLimits
                : ResponseLimits((int)Math.Min((uint)_channelResponseLimits.MaxMessageLength, request.MaxResponseMessageSize));
            var serverNonce = RandomNumberGenerator.GetBytes(_identity?.Policy.SessionNonceLength
                ?? _https?.CertificateUserPolicy?.SessionNonceLength ?? UaBasic256Sha256Parameters.SessionNonceLength);
            var signature = new SignatureData();
            byte[]? serverCertificate = null;
            UaCertificateValidator? httpsTrust = null;
            using var certificateUserIdentity = !HasApplicationProof
                ? _https?.CertificateUserPolicy != null ? _server.CopyIdentity() : _server.CopyUserNameTokenIdentity() : null;
            if (HasApplicationProof)
            {
                _identity!.Policy.ValidateSessionNonce(request.ClientNonce, _channelClientNonce);
                using var presented = UaCertificateChain.Read(request.ClientCertificate);
                if (!presented.Certificate.RawDataMemory.Span.SequenceEqual(_peerIdentity!.Certificate.RawDataMemory.Span))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The session certificate does not identify the secure channel sender.");
                if (!string.Equals(request.ClientDescription?.ApplicationUri, _peerApplicationUri, StringComparison.Ordinal))
                    throw new UaException(UaStatusCodes.BadCertificateUriInvalid, "The session application URI does not identify the secure channel sender.");
                if (_https != null)
                {
                    httpsTrust = _server.CertificateValidator;
                    try { httpsTrust.ValidateChain(presented.Encoded, _peerApplicationUri!, securityPolicyUri: _identity.Policy.Uri); }
                    catch (UaException) { _server.Configuration?.RecordRejected(presented.Certificate.RawDataMemory.Span); throw; }
                }
                serverCertificate = _identity.Encoded.AsSpan().ToArray();
                var proof = SessionProof(true, false, request.ClientCertificate, serverCertificate, request.ClientNonce, serverNonce);
                signature = _identity.Policy.SignApplication(_identity.Certificate, proof.Prefix.Span, proof.Nonce.Span);
            }
            else if (certificateUserIdentity != null)
                serverCertificate = certificateUserIdentity.Encoded.AsSpan().ToArray();
            var session = new UaServerSession
            {
                Connection = _https == null ? this : null,
                HttpsTransport = _https,
                HttpsClientLeaf = _https?.RequiresClientCertificate == true ? _httpsClientCertificate.ToArray() : null,
                HttpsIdentityEpoch = _https?.RequiresClientCertificate == true ? _identity!.Epoch : null,
                HttpsValidatedTrust = httpsTrust,
                TransportProfileUri = _https == null ? _server.TransportProfileUri : _https.ProfileUri,
                ApplicationUri = request.ClientDescription?.ApplicationUri,
                ClientName = request.ClientDescription?.ApplicationName.Text,
                Timeout = double.IsFinite(request.RequestedSessionTimeout) ? Math.Clamp(request.RequestedSessionTimeout, 1000, 3600000) : 60000,
                LastActivity = _server.TimeProvider.GetTimestamp(),
                MaximumResponseLength = limits.MaxMessageLength,
                ResponseLimits = limits,
                SecurityMode = _channelMode,
                SecurityPolicyUri = _identity?.Policy.Uri ?? UaSecurityPolicies.None,
                ServerNonce = serverNonce,
                ClientNonce = request.ClientNonce?.AsSpan().ToArray(),
                ClientCertificate = request.ClientCertificate?.AsSpan().ToArray(),
                ServerCertificate = serverCertificate
            };
            UaExtensionObject additional;
            session.Diagnostics = new UaSessionDiagnostics(_server, session, request);
            try
            {
                additional = HasApplicationProof
                    ? UaEphemeralSessionKey.Process(request.RequestHeader.AdditionalHeader, _identity!, ref session.UserSessionKey, true, false) : default;
                _server.RegisterSession(session);
            }
            catch
            {
                session.Retire(_server, true);
                throw;
            }
            BindSession(session, limits);
            return ValueTask.FromResult(new CreateSessionResponse
            {
                ResponseHeader = new ResponseHeader { AdditionalHeader = additional },
                SessionId = session.SessionId,
                AuthenticationToken = session.AuthenticationToken,
                RevisedSessionTimeout = session.Timeout,
                ServerNonce = serverNonce.AsSpan().ToArray(),
                ServerCertificate = serverCertificate?.AsSpan().ToArray(),
                ServerEndpoints = _https == null ? _server.DescribeEndpoints(_identity, _endpoint)
                    : new[] { _https.DescribeEndpoint(_identity ?? certificateUserIdentity) },
                ServerSignature = signature,
                MaxRequestMessageSize = (uint)(_https?.Options.Limits.MaxMessageLength ?? _server.Limits.MaxMessageLength)
            });
        }
    }

    /// <summary>
    /// 应用签名通过后验证端点身份；匿名Sign不得跨通道，失败不替换激活状态、挑战或闲置期限。
    /// </summary>
    /// <remarks>局部Activate统一提交新挑战、身份与订阅上下文；管理账户的提交在目录锁内再次核对原凭据。</remarks>
    public ValueTask<ActivateSessionResponse> ActivateSessionAsync(ActivateSessionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = RequestSession?.AuthenticationToken == request.RequestHeader.AuthenticationToken ? RequestSession
            : _server.FindSession(request.RequestHeader.AuthenticationToken);
        lock (session.Gate)
        {
            if (session.Retired)
                throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The session is closed.");
            if (session.IsExpired(_server.TimeProvider))
            {
                _server.RetireSession(session, true, timeout: true);
                throw new UaException(UaStatusCodes.BadSessionClosed, "UA session has expired.");
            }
            if (_https != null && !ReferenceEquals(session.HttpsTransport, _https))
                throw new UaException(UaStatusCodes.BadSecureChannelIdInvalid, "The session belongs to another HTTPS transport.");
            ValidateHttpsBinding(session);
            var migrating = !IsSessionBound(session);
            if (migrating && !session.Activated)
                throw new UaException(UaStatusCodes.BadSessionNotActivated, "The session must first be activated on its creating channel.");
            if (_channelMode != session.SecurityMode || (_identity?.Policy.Uri ?? UaSecurityPolicies.None) != session.SecurityPolicyUri
                || session.TransportProfileUri != (_https == null ? _server.TransportProfileUri : _https.ProfileUri))
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The recovery channel does not match the session security policy and mode.");
            if (HasApplicationProof)
            {
                using var original = UaCertificateChain.Read(session.ClientCertificate);
                if (!original.Certificate.RawDataMemory.Span.SequenceEqual(_peerIdentity!.Certificate.RawDataMemory.Span)
                    || !string.Equals(session.ApplicationUri, _peerApplicationUri, StringComparison.Ordinal))
                    throw new UaException(UaStatusCodes.BadCertificateInvalid, "The recovery channel does not identify the creating application.");
                var proof = SessionProof(false, false, session.ClientCertificate, session.ServerCertificate, session.ClientNonce, session.ServerNonce);
                _identity!.Policy.VerifyApplication(_peerIdentity!.Certificate, request.ClientSignature, proof.Prefix.Span, proof.Nonce.Span);
            }
            var credentialsExpiry = DateTime.MaxValue;
            UaUserSessionIdentity? managedIdentity = null;
            List<UaRoleCertificateIdentity>? userCertificates = null;
            UaCertificateValidator? userTrust = null;
            var certificatePolicy = HasApplicationProof ? _identity!.Policy : _https?.CertificateUserPolicy;
            UaSubscriptionOwner owner;
            var token = UaMessageEncoding.DecodeExtension(request.UserIdentityToken);
            switch (token)
            {
                case AnonymousIdentityToken { PolicyId: "anonymous" } when (_https == null ? _server.AllowAnonymous : _https.Options.AllowAnonymous):
                    owner = new UaSubscriptionOwner(UserTokenType.Anonymous, session.ApplicationUri, HasApplicationProof);
                    break;
                case UserNameIdentityToken user when _https != null && !HasApplicationProof:
                    managedIdentity = _server.UserManagement is { } httpsManager ? new UaUserSessionIdentity(httpsManager) : null;
                    ValidateHttpsUserName(user, managedIdentity == null ? _server.UserNameValidator : managedIdentity.Validate);
                    owner = new UaSubscriptionOwner(UserTokenType.UserName, user.UserName, true);
                    break;
                case UserNameIdentityToken user when _https == null && _channelMode == MessageSecurityMode.None
                    && (_server.UserNameValidator != null || _server.UserManagement != null):
                    managedIdentity = (_server.UserNameTokenSecurity != null || _server.AllowUnsecuredUserName)
                        && _server.UserManagement is { } unsecuredManager ? new UaUserSessionIdentity(unsecuredManager) : null;
                    using (var recipient = _server.CopyUserNameTokenIdentity())
                    {
                        if (recipient != null)
                        {
                            if (user.PolicyId != "username" || !recipient.Encoded.AsSpan().SequenceEqual(session.ServerCertificate))
                                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username recipient differs from the session identity.");
                            recipient.Policy.ValidateUserName(user, recipient.Certificate, recipient.Certificate,
                                session.ServerNonce, null, managedIdentity == null ? _server.UserNameValidator! : managedIdentity.Validate, _server.TimeProvider);
                        }
                        else UaUserNameToken.ValidateUnsecured(user, !_server.AllowUnsecuredUserName ? null
                            : managedIdentity == null ? _server.UserNameValidator : managedIdentity.Validate);
                    }
                    owner = new UaSubscriptionOwner(UserTokenType.UserName, user.UserName, false);
                    break;
                case UserNameIdentityToken { PolicyId: "username" } user when HasApplicationProof && (_server.UserNameValidator != null || _server.UserManagement != null):
                    managedIdentity = _server.UserManagement is { } manager ? new UaUserSessionIdentity(manager) : null;
                    _identity!.Policy.ValidateUserName(user, _identity.Certificate, _peerIdentity!.Certificate,
                        session.ServerNonce, session.UserSessionKey, managedIdentity == null ? _server.UserNameValidator! : managedIdentity.Validate, _server.TimeProvider);
                    owner = new UaSubscriptionOwner(UserTokenType.UserName, user.UserName, HasApplicationProof);
                    break;
                case X509IdentityToken { PolicyId: "certificate" } certificate when certificatePolicy != null && _server.UserCertificateAuthentication != null:
                    userCertificates = new();
                    userTrust = _server.UserCertificateValidator;
                    credentialsExpiry = UaUserCertificateToken.Validate(certificate, request.UserTokenSignature, certificatePolicy,
                        session.ServerCertificate, session.ServerNonce, _server.UserCertificateAuthentication,
                        HasApplicationProof ? SessionProof(false, true, session.ClientCertificate, session.ServerCertificate, session.ClientNonce, session.ServerNonce)
                            : UaSessionSignatureData.CreateUnsecuredUser(certificatePolicy, session.ServerCertificate, session.ClientNonce, session.ServerNonce),
                        validatedIdentity: proven => userCertificates.Add(new(proven.Thumbprint, UaRoleSessionIdentity.Subject(proven))),
                        validator: userTrust, rejectedIdentity: rejected => _server.Configuration?.RecordRejected(rejected.RawDataMemory.Span, userToken: true));
                    owner = new UaSubscriptionOwner(UserTokenType.Certificate, Convert.ToHexString(SHA256.HashData(certificate.CertificateData!)), HasApplicationProof || _https != null);
                    break;
                default:
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The identity token does not match an enabled endpoint policy.");
            }
            if (migrating && _channelMode == MessageSecurityMode.Sign && owner.TokenType == UserTokenType.Anonymous)
                throw new UaException(UaStatusCodes.BadIdentityChangeNotSupported, "Anonymous sessions cannot move to a Sign-only SecureChannel.");
            if (migrating && (owner.TokenType != session.Owner.TokenType || !string.Equals(owner.Key, session.Owner.Key, StringComparison.Ordinal)))
                throw new UaException(UaStatusCodes.BadIdentityChangeNotSupported, "A recovery channel must reactivate the same user identity.");
            UaExtensionObject additional = default;
            var nextNonce = RandomNumberGenerator.GetBytes(_identity?.Policy.SessionNonceLength
                ?? _https?.CertificateUserPolicy?.SessionNonceLength ?? UaBasic256Sha256Parameters.SessionNonceLength);
            var roleIdentity = new UaRoleSessionIdentity(new EndpointType
            {
                EndpointUrl = (_endpoint ?? _server.Endpoint)?.AbsoluteUri,
                SecurityMode = _channelMode,
                SecurityPolicyUri = session.SecurityPolicyUri,
                TransportProfileUri = session.TransportProfileUri
            },
                    HasApplicationProof, session.ApplicationUri, userCertificates?.ToArray());
            var certificateIdentity = userTrust != null && _server.Configuration?.UserTokenTrustList != null
                ? new UaUserCertificateSessionIdentity(_server, ((X509IdentityToken)token!).CertificateData!, certificatePolicy!.Uri, userTrust, roleIdentity) : null;
            var authorization = new UaAuthorizationContext(_server.AddressSpace, _server.AuthorizationPolicy,
                new UaAuthenticatedUser(owner.TokenType, owner.Key, session.ApplicationUri, session.AuthenticationToken),
                _https == null ? _channelMode : MessageSecurityMode.SignAndEncrypt, _server.TimeProvider, credentialsExpiry, roleIdentity, managedIdentity, certificateIdentity);
            void Activate()
            {
                if (certificateIdentity?.Check() is { } userStatus && userStatus != UaStatusCodes.Good)
                    throw new UaException(userStatus, "The user trust changed before session activation.");
                additional = HasApplicationProof
                    ? UaEphemeralSessionKey.Process(request.RequestHeader.AdditionalHeader, _identity!, ref session.UserSessionKey, false,
                        token is UserNameIdentityToken && session.UserSessionKey != null) : default;
                if (session.ServerNonce != null) CryptographicOperations.ZeroMemory(session.ServerNonce);
                session.ServerNonce = nextNonce;
                session.Activated = true;
                session.CredentialsExpiryUtc = credentialsExpiry;
                var sameUser = owner.TokenType == session.Owner.TokenType && string.Equals(owner.Key, session.Owner.Key, StringComparison.Ordinal);
                if (!sameUser)
                    session.Continuations.Clear();
                session.Owner = owner;
                session.Authorization?.Retire();
                session.Authorization = authorization;
                if (session.History != null)
                {
                    var previousHistory = session.History;
                    session.History = sameUser ? previousHistory.Resume(_server.AddressSpace.ApplyDataEncoding, authorization) : null;
                    previousHistory.Dispose();
                }
                session.Connection = _https == null ? this : null;
                session.HttpsTransport = _https;
                BindSession(session, ResponseLimits(Math.Min(_channelResponseLimits.MaxMessageLength, session.MaximumResponseLength)));
                _server.UpdateSubscriptionIdentity(session.AuthenticationToken, owner, authorization);
                session.LastActivity = _server.TimeProvider.GetTimestamp();
                session.Diagnostics?.Activated(owner, request.LocaleIds);
            }
            try
            {
                if (managedIdentity == null) Activate();
                else managedIdentity.Manager.CommitActivation(managedIdentity, Activate);
            }
            catch { if (!ReferenceEquals(session.ServerNonce, nextNonce)) CryptographicOperations.ZeroMemory(nextNonce); throw; }
            return ValueTask.FromResult(new ActivateSessionResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    AdditionalHeader = additional,
                    ServiceResult = managedIdentity?.IsRestricted == true ? UaStatusCodes.GoodPasswordChangeRequired : UaStatusCodes.Good
                },
                ServerNonce = nextNonce.AsSpan().ToArray(),
                Results = Array.Empty<uint>()
            });
        }
    }

    /// <summary>None用户密码只在已验证TLS的宿主入口接受，借用验证器后立即清除独占密码副本。</summary>
    private static void ValidateHttpsUserName(UserNameIdentityToken user, UaUserNameValidator? validator)
    {
        try
        {
            if (validator == null || user.PolicyId != "username" || string.IsNullOrEmpty(user.UserName)
                || !string.IsNullOrEmpty(user.EncryptionAlgorithm) || user.Password == null || user.Password.Length > UaUserNameToken.MaximumPasswordLength)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username token does not match the HTTPS endpoint policy.");
            if (!validator(user.UserName, user.Password))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The HTTPS session user credentials were rejected.");
        }
        finally { user.Password?.AsSpan().Clear(); }
    }

    /// <summary>
    /// 允许关闭已创建但尚未激活的会话，认证与期限检查仍执行，关闭后立即使续点和挑战失效。
    /// </summary>
    public ValueTask<CloseSessionResponse> CloseSessionAsync(CloseSessionRequest request, CancellationToken cancellationToken)
    {
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader, false, false);
            ClearSession(request.DeleteSubscriptions);
        }
        return ValueTask.FromResult(new CloseSessionResponse());
    }

    /// <summary>
    /// 在会话锁内统一撤销认证和资源；连接索引在请求收尾的连接锁内删除，避免异步历史清理交叉取得两把锁。
    /// </summary>
    private void ClearSession(bool deleteSubscriptions = true, bool timeout = false)
    {
        if (RequestSession is { } session)
        {
            if (session.Retired || IsSessionBound(session)) _server.RetireSession(session, deleteSubscriptions, timeout: timeout);
            _currentRequest.Value!.Session = null;
        }
    }

    /// <summary>在连接请求门内固定原请求及会话配额；冷绑定回收退休或迁移引用，不为旧通道保留无界索引。</summary>
    private void BindSession(UaServerSession session, UaEncodingLimits limits)
    {
        session.ResponseLimits = limits;
        var state = _currentRequest.Value!;
        state.Session = session; state.ResponseLimits = limits;
        if (_boundSessions == null) return;
        foreach (var pair in _boundSessions)
            if (pair.Value.Retired || !ReferenceEquals(pair.Value.Connection, this)) _boundSessions.Remove(pair.Key);
        _boundSessions[session.AuthenticationToken] = session;
    }

    /// <summary>
    /// 取消相同会话中指定句柄的在途请求，不按线 RequestId 猜测请求。
    /// </summary>
    public ValueTask<CancelResponse> CancelAsync(CancelRequest request, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(new CancelResponse
        {
            CancelCount = _https == null
            ? CancelRequests(request.RequestHeader.AuthenticationToken, request.RequestHandle)
            : _https.CancelRequests(request.RequestHeader.AuthenticationToken, request.RequestHandle)
        });
    }

    /// <summary>按请求最初绑定的Session和句柄取消，HTTP并发请求与TCP连接复用同一取消计数规则。</summary>
    internal uint CancelRequests(UaNodeId session, uint handle)
    {
        if (_https != null)
        {
            var state = Volatile.Read(ref _httpsRequest);
            return state != null && state.AuthenticationToken == session && state.RequestHandle == handle && state.TryCancel() ? 1u : 0u;
        }
        UaServerRequest[] requests;
        lock (_gate)
            requests = _requests.Values.Where(value => value.RequestHandle == handle && value.AuthenticationToken == session).ToArray();
        uint count = 0;
        foreach (var value in requests)
        {
            if (value.TryCancel())
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// 读取逐节点属性并按 TimestampsToReturn 裁剪时标。
    /// </summary>
    public ValueTask<ReadResponse> ReadAsync(ReadRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToRead);
        if (!double.IsFinite(request.MaxAge) || request.MaxAge < 0)
            throw new UaException(UaStatusCodes.BadMaxAgeInvalid, "Invalid UA MaxAge.");
        if ((uint)request.TimestampsToReturn > 3)
            throw new UaException(UaStatusCodes.BadTimestampsToReturnInvalid, "Invalid UA timestamp selection.");
        var count = request.NodesToRead!.Length;
        var pooled = _https == null && _currentRequest.Value != null ? new UaPooledReadResponse(count) : null;
        var result = pooled?.Buffer ?? new UaDataValue[count];
        try
        {
            var now = _server.TimeProvider.GetUtcNow().UtcDateTime;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = request.NodesToRead[index];
                UaDataValue value;
                try
                {
                    value = !_server.AddressSpace.TryGetNode(item.NodeId, out var node) ? new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown) :
                        _server.AddressSpace.ApplyDataEncoding(node!.ReadAuthorized(item.AttributeId, Authorization, string.IsNullOrEmpty(item.IndexRange) ? null : UaNumericRange.Parse(item.IndexRange)),
                            item.AttributeId, item.DataEncoding);
                }
                catch (UaException exception)
                {
                    value = new UaDataValue(null, exception.StatusCode);
                }

                value = value with { ServerTimestamp = now };
                result[index] = value.WithTimestamps(request.TimestampsToReturn);
            }
            return ValueTask.FromResult<ReadResponse>(pooled ?? new ReadResponse { Results = result });
        }
        catch
        {
            pooled?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 逐项写入变量值或标准可写元数据，权限、类型及失败均按本项隔离。
    /// </summary>
    public ValueTask<WriteResponse> WriteAsync(WriteRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToWrite);
        var results = new uint[request.NodesToWrite!.Length];
        var now = _server.TimeProvider.GetUtcNow().UtcDateTime;
        var authorization = Authorization;
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = request.NodesToWrite[index];
            try
            {
                var pending = _server.AddressSpace.WriteAttributeAsync(item, now, authorization, cancellationToken);
                if (!pending.IsCompletedSuccessfully)
                    return CompleteWritesAsync(request, results, index, pending, now, authorization, cancellationToken);
                results[index] = pending.Result;
            }
            catch (UaException exception)
            {
                results[index] = exception.StatusCode;
            }
        }
        return ValueTask.FromResult(new WriteResponse { Results = results });
    }

    /// <summary>只有未同步完成的业务值创建异步续体，恢复后仍按原请求顺序执行并隔离逐项协议错误。</summary>
    private async ValueTask<WriteResponse> CompleteWritesAsync(WriteRequest request, uint[] results, int index,
        ValueTask<uint> pending, DateTime timestamp, UaAuthorizationContext? authorization, CancellationToken cancellationToken)
    {
        while (true)
        {
            try { results[index] = await pending.ConfigureAwait(false); }
            catch (UaException exception) { results[index] = exception.StatusCode; }
            if (++index == results.Length) break;
            cancellationToken.ThrowIfCancellationRequested();
            try { pending = _server.AddressSpace.WriteAttributeAsync(request.NodesToWrite![index], timestamp, authorization, cancellationToken); }
            catch (UaException exception) { pending = ValueTask.FromResult(exception.StatusCode); }
        }
        return new WriteResponse { Results = results };
    }

    /// <summary>
    /// 按请求顺序调用方法，每项验证及业务失败独立返回；取消停止后续未执行的方法。
    /// </summary>
    public async ValueTask<CallResponse> CallAsync(CallRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.MethodsToCall);
        var authorization = Authorization;
        var results = new CallMethodResult[request.MethodsToCall!.Length];
        UaDeferredResponse? deferred = null;
        try
        {
            for (var index = 0; index < results.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = request.MethodsToCall[index];
                if (_server.Configuration != null && (item.MethodId == UaServerConfigurationIds.ResetToServerDefaultsInstanceId
                    || item.MethodId == UaConfigurationFileIds.InstanceCloseAndUpdate))
                    deferred ??= new();
                results[index] = await _server.AddressSpace.CallAuthorizedAsync(item, authorization, cancellationToken,
                    RequestSession?.SessionId ?? default, RequestSession?.ClientName, request.RequestHeader.AuditEntryId, deferred).ConfigureAwait(false);
                _server.AuditMethod(item, results[index], authorization?.User, request.RequestHeader.AuditEntryId);
            }
        }
        catch { deferred?.Complete(results, false); throw; }

        return new CallResponse
        {
            Results = results,
            DeferredResponse = deferred
        };
    }

    /// <summary>标准 AddNodes 逐项提交，每项失败保留独立状态和空身份，后继项继续执行。</summary>
    public ValueTask<AddNodesResponse> AddNodesAsync(AddNodesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToAdd);
        var results = new AddNodesResult[request.NodesToAdd!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[index] = request.NodesToAdd[index] is { } item ? AuthorizeExpanded(item.ParentNodeId, PermissionType.AddNode) is var status && status != UaStatusCodes.Good
                ? new AddNodesResult { StatusCode = status } : _server.AddressSpace.CreateNode(item)
                : new AddNodesResult { StatusCode = UaStatusCodes.BadNothingToDo };
        }
        return ValueTask.FromResult(new AddNodesResponse { Results = results });
    }

    /// <summary>引用添加沿真实地址空间执行原子双向提交，不因同批错误撤销其它成功项。</summary>
    public ValueTask<AddReferencesResponse> AddReferencesAsync(AddReferencesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.ReferencesToAdd);
        var results = new uint[request.ReferencesToAdd!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[index] = request.ReferencesToAdd[index] is { } item ? AuthorizeExisting(item.SourceNodeId, PermissionType.AddReference) is var status && status != UaStatusCodes.Good
                ? status : _server.AddressSpace.AddReference(item) : UaStatusCodes.BadNothingToDo;
        }
        return ValueTask.FromResult(new AddReferencesResponse { Results = results });
    }

    /// <summary>删除节点时保留独立监控实例的退场状态，并按请求决定是否清理目标引用。</summary>
    public ValueTask<DeleteNodesResponse> DeleteNodesAsync(DeleteNodesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToDelete);
        var results = new uint[request.NodesToDelete!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[index] = request.NodesToDelete[index] is { } item ? AuthorizeExisting(item.NodeId, PermissionType.DeleteNode) is var status && status != UaStatusCodes.Good
                ? status : _server.DeleteProgramFromClient(item.NodeId) ?? _server.AddressSpace.DeleteNode(item) : UaStatusCodes.BadNothingToDo;
        }
        return ValueTask.FromResult(new DeleteNodesResponse { Results = results });
    }

    /// <summary>删除引用区分方向、双向选项与不存在的关系，结果保持请求顺序。</summary>
    public ValueTask<DeleteReferencesResponse> DeleteReferencesAsync(DeleteReferencesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.ReferencesToDelete);
        var results = new uint[request.ReferencesToDelete!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[index] = request.ReferencesToDelete[index] is { } item ? AuthorizeExisting(item.SourceNodeId, PermissionType.RemoveReference) is var status && status != UaStatusCodes.Good
                ? status : _server.AddressSpace.DeleteReference(item) : UaStatusCodes.BadNothingToDo;
        }
        return ValueTask.FromResult(new DeleteReferencesResponse { Results = results });
    }

    /// <summary>
    /// 浏览结果按请求上限分页，续点绑定当前 Session。
    /// </summary>
    public ValueTask<BrowseResponse> BrowseAsync(BrowseRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToBrowse);
        var view = _server.AddressSpace.CreateViewSnapshot(request.View);
        var results = new BrowseResult[request.NodesToBrowse!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var description = request.NodesToBrowse[index];
                if (!_server.AddressSpace.TryGetNode(description.NodeId, out var root))
                    throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The browse node does not exist.");
                var status = AuthorizeExisting(description.NodeId, PermissionType.Browse);
                if (status != UaStatusCodes.Good) throw new UaException(status, "The session cannot browse this node.");
                var references = _server.AddressSpace.CaptureBrowse(description, view, request.RequestedMaxReferencesPerNode);
                results[index] = MakePage(root!, references, 0, request.RequestedMaxReferencesPerNode);
            }
            catch (UaException exception)
            {
                results[index] = new BrowseResult { StatusCode = exception.StatusCode };
            }
        }
        return ValueTask.FromResult(new BrowseResponse { Results = results });
    }

    /// <summary>
    /// 按每条浏览路径返回独立结果，一条路径的缺失或非法名称不覆盖其他路径的成功值。
    /// </summary>
    public ValueTask<TranslateBrowsePathsToNodeIdsResponse> TranslateBrowsePathsToNodeIdsAsync(
        TranslateBrowsePathsToNodeIdsRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.BrowsePaths);
        var results = new BrowsePathResult[request.BrowsePaths!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[index] = _server.AddressSpace.Translate(request.BrowsePaths[index], Authorization);
        }
        return ValueTask.FromResult(new TranslateBrowsePathsToNodeIdsResponse { Results = results });
    }

    /// <summary>
    /// 消费旧续点并发出下一页；重复消费或跨会话 Token 返回逐项错误。
    /// </summary>
    public ValueTask<BrowseNextResponse> BrowseNextAsync(BrowseNextRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.ContinuationPoints);
        var results = new BrowseResult[request.ContinuationPoints!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            var bytes = request.ContinuationPoints[index];
            UaBrowseContinuation? continuation = null;
            lock (SessionGate)
                if (RequestSession is { } session && bytes is { Length: 16 })
                    session.Continuations.Remove(new Guid(bytes), out continuation);
            results[index] = continuation == null ? new BrowseResult { StatusCode = UaStatusCodes.BadContinuationPointInvalid } : request.ReleaseContinuationPoints
                ? new BrowseResult() : MakePage(continuation.Node, continuation.References, continuation.Offset, continuation.PageSize);
        }
        return ValueTask.FromResult(new BrowseNextResponse { Results = results });
    }

    /// <summary>
    /// 固定一页及剩余位置；完整且无需过滤时转交当前快照，其余结果保持独占，续点只引用未改写的原快照。
    /// </summary>
    private BrowseResult MakePage(UaNode node, UaBrowseSnapshot references, int offset, uint maximum)
    {
        if (node.IsDeleted || !_server.AddressSpace.TryGetNode(node.NodeId, out var current) || !ReferenceEquals(current, node))
            return new BrowseResult { StatusCode = UaStatusCodes.BadContinuationPointInvalid };
        var status = Authorization?.Check(node, PermissionType.Browse) ?? UaStatusCodes.Good;
        if (status != UaStatusCodes.Good) return new BrowseResult { StatusCode = status };
        var capacity = (int)Math.Min((uint)(references.Length - offset), maximum == 0 ? uint.MaxValue : maximum);
        ReferenceDescription[]? page = offset == 0 && capacity == references.Length ? null : new ReferenceDescription[capacity];
        var count = 0;
        var next = offset;
        while (next < references.Length && count < capacity)
        {
            var position = next++;
            var targetId = references.Target(position);
            if (targetId.ServerIndex == 0 && targetId.NamespaceUri == null
                && (!_server.AddressSpace.TryGetNode(targetId.NodeId, out var target)
                    || (Authorization?.Check(target!, PermissionType.Browse) ?? UaStatusCodes.Good) != UaStatusCodes.Good))
            {
                if (page == null)
                {
                    page = new ReferenceDescription[capacity];
                    references.Descriptions!.AsSpan(0, count).CopyTo(page);
                }
                continue;
            }
            if (page != null) page[count] = references.Description(position);
            count++;
        }
        byte[]? continuation = null;
        if (next < references.Length)
        {
            lock (SessionGate)
            {
                if (RequestSession is not { } session || session.Continuations.Count >= MaximumBrowseContinuationPoints)
                    return new BrowseResult { StatusCode = UaStatusCodes.BadNoContinuationPoints };
                var token = Guid.NewGuid();
                session.Continuations.Add(token, new UaBrowseContinuation(node, references, next, maximum));
                continuation = token.ToByteArray();
            }
        }
        if (count == 0) page = Array.Empty<ReferenceDescription>();
        else if (page == null) page = references.Descriptions!;
        else if (page.Length != count) Array.Resize(ref page, count);
        return new BrowseResult
        {
            References = page,
            ContinuationPoint = continuation
        };
    }

    /// <summary>
    /// 注册节点允许返回原标识，保留客户端缓存语义而不制造无效别名。
    /// </summary>
    public ValueTask<RegisterNodesResponse> RegisterNodesAsync(RegisterNodesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToRegister);
        return ValueTask.FromResult(new RegisterNodesResponse { RegisteredNodeIds = request.NodesToRegister });
    }

    /// <summary>
    /// 原标识注册无需释放额外索引，但仍验证空操作边界。
    /// </summary>
    public ValueTask<UnregisterNodesResponse> UnregisterNodesAsync(UnregisterNodesRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToUnregister);
        return ValueTask.FromResult(new UnregisterNodesResponse());
    }

    /// <summary>
    /// 在会话锁内登记订阅，关闭不能在认证检查与状态提交之间插入。
    /// </summary>
    public ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(CreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.Create(request, SubscriptionOwner, Authorization));
        }
    }

    /// <summary>
    /// 修改仅作用于当前认证会话拥有的订阅。
    /// </summary>
    public ValueTask<ModifySubscriptionResponse> ModifySubscriptionAsync(ModifySubscriptionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.Modify(request));
        }
    }

    /// <summary>
    /// 逐项变更发布开关，不中断采样或其他订阅。
    /// </summary>
    public ValueTask<SetPublishingModeResponse> SetPublishingModeAsync(SetPublishingModeRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.SetPublishing(request));
        }
    }

    /// <summary>
    /// 逐项删除并归还容量，最后一个订阅删除时结束剩余 Publish。
    /// </summary>
    public ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(DeleteSubscriptionsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.Delete(request));
        }
    }

    /// <summary>
    /// 以当前会话和节点模型建立监控，服务模型不作为后台可变配置保留。
    /// </summary>
    public ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(CreateMonitoredItemsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
        }
        return _server.Subscriptions.CreateItemsAsync(request, cancellationToken);
    }

    /// <summary>
    /// 修改监控参数时保持逐项失败隔离和原有队列所有权。
    /// </summary>
    public ValueTask<ModifyMonitoredItemsResponse> ModifyMonitoredItemsAsync(ModifyMonitoredItemsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
        }
        return _server.Subscriptions.ModifyItemsAsync(request, cancellationToken);
    }

    /// <summary>
    /// 监控模式改变由同一状态机处理，禁用立即撤销旧采样。
    /// </summary>
    public ValueTask<SetMonitoringModeResponse> SetMonitoringModeAsync(SetMonitoringModeRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.SetMonitoring(request));
        }
    }

    /// <summary>
    /// 删除监控项同时清理关联，不影响其他会话的同数字句柄。
    /// </summary>
    public ValueTask<DeleteMonitoredItemsResponse> DeleteMonitoredItemsAsync(DeleteMonitoredItemsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.DeleteItems(request));
        }
    }

    /// <summary>
    /// 触发关系只在当前订阅的服务器项身份之间建立。
    /// </summary>
    public ValueTask<SetTriggeringResponse> SetTriggeringAsync(SetTriggeringRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.SetTriggering(request));
        }
    }

    /// <summary>
    /// 异步等待不持有连接锁，交付前再次核对认证与凭据，等待期间关闭或到期不能泄露业务数据。
    /// </summary>
    public async ValueTask<PublishResponse> PublishAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        ValueTask<PublishResponse> pending;
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            pending = _server.Subscriptions.Publish(request, cancellationToken);
        }
        var response = await pending.ConfigureAwait(false);
        lock (SessionGate)
            ValidateSession(request.RequestHeader, refreshActivity: false);
        return response;
    }

    /// <summary>
    /// 重传只访问当前认证会话的独占缓存，响应正文与缓存分离。
    /// </summary>
    public ValueTask<RepublishResponse> RepublishAsync(RepublishRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.Republish(request));
        }
    }

    /// <summary>
    /// 目标会话认证和订阅转移提交共享连接锁，关闭及重新认证不能在权限检查后交错提交。
    /// </summary>
    public ValueTask<TransferSubscriptionsResponse> TransferSubscriptionsAsync(TransferSubscriptionsRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            return ValueTask.FromResult(_server.Subscriptions.Transfer(request, SubscriptionOwner, Authorization));
        }
    }

    /// <summary>
    /// 历史读取进入独立 provider，交付前再次校验会话，关闭后的迟到页不能泄露数据。
    /// </summary>
    public async ValueTask<HistoryReadResponse> HistoryReadAsync(HistoryReadRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.NodesToRead);
        using var independent = _sessionlessAuthorization == null && _currentRequest.Value?.SessionlessAuthorization == null ? null
            : new UaHistorySession(_server, _server.AddressSpace.ApplyDataEncoding, Authorization, allowContinuationPoints: false);
        UaHistorySession history;
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            history = independent ?? (RequestSession!.History ??= new UaHistorySession(_server, _server.AddressSpace.ApplyDataEncoding, Authorization));
        }
        var response = await history.ReadAsync(request, cancellationToken).ConfigureAwait(false);
        lock (SessionGate) ValidateSession(request.RequestHeader, refreshActivity: false);
        return response;
    }

    /// <summary>
    /// 修改使用认证后的稳定作者，不把任意请求字段当作审计身份，未确定结果不自动重放。
    /// </summary>
    public async ValueTask<HistoryUpdateResponse> HistoryUpdateAsync(HistoryUpdateRequest request, CancellationToken cancellationToken)
    {
        ValidateCount(request.HistoryUpdateDetails);
        using var independent = _sessionlessAuthorization == null && _currentRequest.Value?.SessionlessAuthorization == null ? null
            : new UaHistorySession(_server, _server.AddressSpace.ApplyDataEncoding, Authorization, allowContinuationPoints: false);
        UaHistorySession history;
        string? userName;
        lock (SessionGate)
        {
            ValidateSession(request.RequestHeader);
            history = independent ?? (RequestSession!.History ??= new UaHistorySession(_server, _server.AddressSpace.ApplyDataEncoding, Authorization));
            userName = independent == null ? SubscriptionOwner.Key : Authorization!.User.Subject;
        }
        return await history.UpdateAsync(request, userName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 仅检查实际存在的管理目标，未知节点仍由原服务返回对应的父/来源/目标状态。
    /// </summary>
    private uint AuthorizeExisting(UaNodeId id, PermissionType permission)
        => Authorization != null && _server.AddressSpace.TryGetNode(id, out var node)
            ? Authorization.Check(node!, permission) : UaStatusCodes.Good;

    /// <summary>
    /// 展开父身份按当前URI目录绑定后授权，不能通过提供NamespaceUri绕过本地父节点权限。
    /// </summary>
    private uint AuthorizeExpanded(UaExpandedNodeId id, PermissionType permission)
    {
        if (id.ServerIndex != 0) return UaStatusCodes.Good;
        var local = id.NodeId;
        if (!string.IsNullOrEmpty(id.NamespaceUri))
        {
            var namespaces = _server.AddressSpace.TextEncodingContext.NamespaceUris;
            var found = false;
            for (var index = 0; index < namespaces.Count; index++)
                if (namespaces[index] == id.NamespaceUri)
                {
                    var ns = checked((ushort)index);
                    local = local.Kind switch
                    {
                        0 => new UaNodeId(local.NumericIdentifier, ns),
                        1 => new UaNodeId(local.StringIdentifier!, ns),
                        2 => new UaNodeId(local.GuidIdentifier, ns),
                        _ => new UaNodeId(local.OpaqueIdentifier.Span, ns)
                    };
                    found = true;
                    break;
                }
            if (!found) return UaStatusCodes.BadParentNodeIdInvalid;
        }
        return AuthorizeExisting(local, permission);
    }

    /// <summary>
    /// 所有批量服务共用操作数边界，避免单个请求无限占用 CPU。
    /// </summary>
    private void ValidateCount(Array? operations)
    {
        if (operations == null || operations.Length == 0)
            throw new UaException(UaStatusCodes.BadNothingToDo, "UA service has no operations.");
        if (operations.Length > _server.MaximumServiceOperations)
            throw new UaException(UaStatusCodes.BadTooManyOperations, "UA service operation limit exceeded.");
    }

    /// <summary>
    /// 停止后不再接受新业务，取消所有遵守连接期限的服务。
    /// </summary>
    internal void Cancel()
    {
        lock (_gate)
        {
            _stopping = true;
            _closeCancellation ??= _closed.CancelAsync();
        }
    }

    /// <summary>
    /// 取消并等待全部业务任务退场；业务取消回调异常不阻止连接重组、续点及令牌源释放。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Cancel();
        Task[] pending;
        lock (_gate)
            pending = _requests.Values.Select(static value => value.Completion).ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        try
        {
            await _closeCancellation!.ConfigureAwait(false);
        }
        catch (AggregateException)
        {
        }

        _secure?.Clear();
        lock (_gate)
        {
            if (_boundSessions != null)
                foreach (var session in _boundSessions.Values)
                    lock (session.Gate)
                        if (ReferenceEquals(session.Connection, this)) session.Connection = null;
            _boundSessions?.Clear();
        }
        if (_channelClientNonce != null)
            CryptographicOperations.ZeroMemory(_channelClientNonce);
        _channelClientNonce = null;
        _peerIdentity?.Dispose();
        _identity?.Dispose();
        _identity = null;
        _closed.Dispose();
    }
}

/// <summary>
/// 同一会话中一次浏览的稳定结果和下一页位置。
/// </summary>
internal sealed record UaBrowseContinuation(UaNode Node, UaBrowseSnapshot References, int Offset, uint PageSize);
