using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;
using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>在宿主拥有的可信TLS上托管HTTPS Binary或Compact JSON会话，全部业务使用源生成服务，不重放失败操作。</summary>
public sealed class UaHttpsClient : IUaServiceTransport, IUaSessionSource, IAsyncDisposable
{
    /// <summary>会话发布、退休和全局准入共用短锁，网络及排空均在锁外执行。</summary>
    private readonly object _gate = new();

    /// <summary>创建与关闭串行，等待者计入全局容量及各自总期限。</summary>
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    /// <summary>发现和生命周期共用独立请求关联，不把外部请求中的认证头当作托管身份。</summary>
    private readonly UaHttpsTransport _management;

    /// <summary>管理和会话传输使用同一真实消息承载及固定预算，不复制 Session 状态机。</summary>
    private readonly Func<UaNodeId, UaHttpsTransportOptions, UaHttpsTransport> _createTransport;

    /// <summary>端点选择必须验证实际承载 profile，WSS 不接受同地址的 HTTPS 或其它子协议广告。</summary>
    private readonly string _transportProfile;

    /// <summary>构造时复制的固定选项，语言数组及密码均不再借用调用方缓冲。</summary>
    private readonly UaHttpsClientOptions _options;

    /// <summary>只保留本客户端拥有的密码副本，所有已准入操作退出后才清零。</summary>
    private readonly byte[]? _password;

    /// <summary>身份用户名不可变，明文令牌仅在会话激活期间临时创建。</summary>
    private readonly string? _userName;

    /// <summary>mTLS应用签名的独占私钥快照，实际TLS客户端证书仍由宿主配置。</summary>
    private readonly UaApplicationIdentity? _identity;

    /// <summary>实际广告的UA应用模式独立于TLS始终提供的加密保护，选端点和原会话元数据必须保持一致。</summary>
    private readonly MessageSecurityMode _securityMode;

    /// <summary>显式固定的服务器完整公共链，发现数据不能替换此信任目标。</summary>
    private readonly UaCertificateChain? _serverIdentity;

    /// <summary>构造时选择的服务器应用URI，必须同时匹配证书SAN及每次会话端点。</summary>
    private readonly string? _serverApplicationUri;

    /// <summary>不可变证书信任验证器，创建会话时再次验证有效期及当前显式离线信任。</summary>
    private readonly UaCertificateValidator? _certificateValidator;

    /// <summary>固定服务器应用证书的实际算法，与None端点独立的用户签名策略分别验证。</summary>
    private readonly string? _serverSecurityPolicyUri;

    /// <summary>宿主真实TLS验证回调固定的双叶同时用于None/TLS证书准入及增强会话证明。</summary>
    private readonly UaHttpsTlsBinding? _tlsBinding;

    /// <summary>独立用户证书的自有签名句柄，与应用私钥分别验证并在停止排空后释放。</summary>
    private readonly X509Certificate2? _userCertificate;

    /// <summary>用户证书的实际签名计划，None端点显式选择，mTLS沿用所选应用策略。</summary>
    private readonly UaSecurityPolicy? _certificatePolicy;

    /// <summary>停止时取消发现、生命周期及其门等待，不触碰宿主其它HTTP请求。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>引用身份代表一次逻辑Session，HTTP连接池换连接不会改变该代次。</summary>
    private UaHttpsSessionState? _session;

    /// <summary>创建或关闭中已知但尚未确认清理的远端Token；生命周期门限制为一个，后继创建前必须先处理。</summary>
    private UaNodeId _pendingCleanup;

    /// <summary>全部已准入调用数量，包含生命周期门等待者。</summary>
    private int _active;

    /// <summary>停止后禁止创建响应重新发布会话或再次准入。</summary>
    private bool _stopped;

    /// <summary>仅停止且存在活动调用时创建，普通业务不分配排空任务。</summary>
    private TaskCompletionSource? _drained;

    /// <summary>所有重复释放观察同一次真实排空和远端清理结果。</summary>
    private TaskCompletionSource? _stopCompletion;

    /// <summary>只有内建会话消费者订阅，转换时同步失效类型缓存。</summary>
    private event Action? SessionContextChanged;

    /// <summary>固定None/TLS或显式mTLS身份；应用私钥与用户名缓冲归本实例，HTTP及TLS连接池继续借用。</summary>
    public UaHttpsClient(Uri endpoint, UaHttpsConnectionPool client, UaHttpsClientOptions? options = null)
        : this(endpoint, options, (authentication, transport) => new(endpoint, client, transport with { AuthenticationToken = authentication }), null)
    {
    }

    /// <summary>WSS 消息承载复用完整 Session 生命周期，传输工厂只拥有各认证代次的在途请求。</summary>
    public UaHttpsClient(Uri endpoint, UaHttpsClientOptions? options,
        Func<UaNodeId, UaHttpsTransportOptions, UaHttpsTransport> createTransport, string? transportProfile)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(createTransport);
        options ??= new();
        ArgumentNullException.ThrowIfNull(options.Transport);
        ArgumentNullException.ThrowIfNull(options.PreferredLocales);
        if (!Uri.TryCreate(options.ApplicationUri, UriKind.Absolute, out _)
            || !double.IsFinite(options.RequestedSessionTimeout) || options.RequestedSessionTimeout <= 0)
            throw new ArgumentException("A valid application URI and positive finite session timeout are required.", nameof(options));
        if (!options.Transport.AuthenticationToken.IsNull)
            throw new ArgumentException("The managed HTTPS client owns its authentication token.", nameof(options));
        if (options.UserIdentity != null && options.CertificateIdentity != null)
            throw new ArgumentException("Username and certificate user identities are mutually exclusive.", nameof(options));
        if (options.CertificateUserSecurity != null && (options.Security != null || options.CertificateIdentity == null))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An independent HTTPS certificate user policy requires a certificate identity on a None/TLS endpoint.");
        if (options.Transport.MessageEncoding == UaServiceMessageEncoding.Json && options.Security != null)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "HTTPS JSON requires MessageSecurityMode None instead of UA application security.");
        options.TlsBinding?.ValidateEndpoint(endpoint);
        if (options.Security == null && (options.Transport.SecurityPolicyUri != UaSecurityPolicies.None
            || options.CertificateIdentity != null && options.CertificateUserSecurity == null))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An explicit HTTPS application security identity is required.");
        if (options.UserIdentity is { } identity)
        {
            ArgumentException.ThrowIfNullOrEmpty(identity.UserName);
            if (identity.PasswordUtf8.Length > UaUserNameToken.MaximumPasswordLength)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        }
        UaApplicationIdentity? application = null;
        UaCertificateChain? remote = null;
        X509Certificate2? userCertificate = null;
        try
        {
            var transport = options.Transport;
            if (options.Security is { } security)
            {
                ArgumentNullException.ThrowIfNull(security.CertificateValidator);
                var policy = UaSecurityPolicy.Resolve(security.SecurityPolicyUri);
                if (security.SecurityMode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt) || policy.AuthenticatedEncryption && options.TlsBinding == null
                    || transport.SecurityPolicyUri != UaSecurityPolicies.None && transport.SecurityPolicyUri != policy.Uri)
                    throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "HTTPS mutual TLS requires one Sign or SignAndEncrypt application policy and its enhanced TLS binding.");
                application = new(security.SecurityMode, security.ApplicationCertificate, security.ApplicationCertificateChain,
                    options.ApplicationUri, null, transport.TimeProvider, policy);
                remote = UaCertificateChain.Read(security.ServerCertificate);
                security.CertificateValidator.ValidateChain(remote.Encoded, security.ServerApplicationUri, endpoint.Host, security.SecurityPolicyUri);
                _serverApplicationUri = security.ServerApplicationUri;
                _certificateValidator = security.CertificateValidator;
                _serverSecurityPolicyUri = security.SecurityPolicyUri;
                transport = transport with { SecurityPolicyUri = policy.Uri };
            }
            var certificatePolicy = application?.Policy;
            if (options.CertificateUserSecurity is { } userSecurity)
            {
                ArgumentNullException.ThrowIfNull(userSecurity.CertificateValidator);
                certificatePolicy = UaSecurityPolicy.Resolve(userSecurity.SecurityPolicyUri);
                remote = UaCertificateChain.Read(userSecurity.ServerCertificate);
                userSecurity.CertificateValidator.ValidateChain(remote.Encoded, userSecurity.ServerApplicationUri, endpoint.Host, userSecurity.ServerSecurityPolicyUri);
                _serverApplicationUri = userSecurity.ServerApplicationUri;
                _certificateValidator = userSecurity.CertificateValidator;
                _serverSecurityPolicyUri = userSecurity.ServerSecurityPolicyUri;
            }
            if (options.CertificateIdentity is { } certificate)
            {
                ArgumentNullException.ThrowIfNull(certificate.Certificate);
                UaCertificateValidator.ValidateUserIdentity(certificate.Certificate, transport.TimeProvider.GetUtcNow(), certificatePolicy!);
                if (!certificate.Certificate.HasPrivateKey)
                    throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user certificate requires a private signing key.");
                userCertificate = new(certificate.Certificate);
            }
            _management = createTransport(default, transport);
            Endpoint = endpoint;
            _createTransport = createTransport;
            _transportProfile = transportProfile ?? (transport.ServiceMapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ProfileUri
                : transport.MessageEncoding == UaServiceMessageEncoding.Json ? UaHttpsServerTransport.JsonTransportProfileUri : UaHttpsServerTransport.TransportProfileUri);
            _options = options with
            {
                PreferredLocales = (string[])options.PreferredLocales.Clone(),
                UserIdentity = null,
                Security = null,
                CertificateIdentity = null,
                CertificateUserSecurity = null,
                TlsBinding = null,
                Transport = transport with { }
            };
            _userName = options.UserIdentity?.UserName;
            _password = options.UserIdentity?.PasswordUtf8.ToArray();
            _identity = application;
            _securityMode = options.Security?.SecurityMode ?? MessageSecurityMode.None;
            _serverIdentity = remote;
            _userCertificate = userCertificate;
            _certificatePolicy = certificatePolicy;
            _tlsBinding = options.TlsBinding;
        }
        catch { application?.Dispose(); remote?.Dispose(); userCertificate?.Dispose(); throw; }
    }

    /// <summary>实际请求端点保持完整路径与查询，不采用服务器响应中的替代URL重新拨号。</summary>
    public Uri Endpoint { get; }

    /// <summary>仅完整激活后可见，关闭、到期或明确失效后为空。</summary>
    public UaNodeId AuthenticationToken => Volatile.Read(ref _session)?.AuthenticationToken ?? default;

    /// <summary>远端公开会话标识；不作为认证Token使用。</summary>
    public UaNodeId SessionId => Volatile.Read(ref _session)?.SessionId ?? default;

    /// <summary>服务器修订的会话闲置期限，单位毫秒；没有活动会话时为零。</summary>
    public double RevisedSessionTimeout => Volatile.Read(ref _session)?.Timeout ?? 0;

    /// <summary>保留GoodPasswordChangeRequired等成功细分类，没有活动会话时返回未激活。</summary>
    public uint SessionActivationStatus
    {
        get
        {
            var session = Volatile.Read(ref _session);
            return session == null ? UaStatusCodes.BadSessionNotActivated : Volatile.Read(ref session.ActivationStatus);
        }
    }

    /// <summary>TCP与HTTPS消费者使用同一个内部失效合同，不公开任意生命周期回调。</summary>
    event Action? IUaSessionSource.SessionContextChanged
    {
        add => SessionContextChanged += value;
        remove => SessionContextChanged -= value;
    }

    /// <summary>在一个总期限内发现、创建及激活；失败不发布半成品，并在剩余预算内清理已知远端会话。</summary>
    public async ValueTask OpenSessionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnterOperation();
        try
        {
            using var deadline = new CancellationTokenSource(_options.Transport.OperationTimeout, _options.Transport.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _shutdown.Token);
            var entered = false;
            CreateSessionResponse? created = null;
            UaHttpsTransport? transport = null;
            byte[]? nonce = null;
            UserNameIdentityToken? identity = null;
            UaExtensionObject encodedIdentity = default;
            UaSessionRecovery? activation = null;
            try
            {
                await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
                entered = true;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_stopped, this);
                    if (_session != null) throw new InvalidOperationException("The HTTPS session is already active.");
                }
                if (!_pendingCleanup.IsNull)
                {
                    await CloseRemoteAsync(_pendingCleanup, linked.Token).ConfigureAwait(false);
                    _pendingCleanup = default;
                }
                var discovered = await _management.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = Endpoint.AbsoluteUri }, linked.Token).ConfigureAwait(false);
                var selected = SelectToken(discovered.Endpoints, out var applicationUri);
                if (_tlsBinding != null) _ = _tlsBinding.ServerCertificate;
                var clientCertificate = _identity?.Encoded ?? _tlsBinding?.ClientCertificate;
                nonce = RandomNumberGenerator.GetBytes(_identity?.Policy.SessionNonceLength
                    ?? _certificatePolicy?.SessionNonceLength ?? UaBasic256Sha256Parameters.SessionNonceLength);
                created = await _management.CreateSessionAsync(new CreateSessionRequest
                {
                    ClientDescription = new()
                    {
                        ApplicationUri = _options.ApplicationUri,
                        ApplicationType = ApplicationType.Client,
                        ProductUri = "urn:TOpcUa",
                        ApplicationName = new("TOpcUa")
                    },
                    EndpointUrl = Endpoint.AbsoluteUri,
                    SessionName = _options.SessionName ?? _options.ApplicationUri,
                    RequestHeader = new() { AdditionalHeader = _userName == null ? default : _identity?.Policy.UserNameKeyRequest ?? default },
                    ClientNonce = nonce,
                    ClientCertificate = clientCertificate,
                    RequestedSessionTimeout = _options.RequestedSessionTimeout,
                    MaxResponseMessageSize = (uint)_options.Transport.Limits.MaxMessageLength
                }, linked.Token).ConfigureAwait(false);
                _pendingCleanup = created.AuthenticationToken;
                if (created.SessionId.IsNull || created.AuthenticationToken.IsNull || !double.IsFinite(created.RevisedSessionTimeout)
                    || created.RevisedSessionTimeout <= 0)
                    throw new UaException(UaStatusCodes.BadSessionIdInvalid, "The HTTPS session response contains invalid session identifiers or timeout.");
                var confirmed = SelectToken(created.ServerEndpoints, out var confirmedUri);
                if (confirmed.PolicyId != selected.PolicyId || confirmedUri != applicationUri)
                    throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The HTTPS session endpoint or identity policy differs from discovery.");
                var clientSignature = new SignatureData();
                var userSignature = new SignatureData();
                if (_serverIdentity != null)
                {
                    using var received = UaCertificateChain.Read(created.ServerCertificate);
                    if (!received.Certificate.RawDataMemory.Span.SequenceEqual(_serverIdentity!.Certificate.RawDataMemory.Span))
                        throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS session server certificate differs from the selected application.");
                    _certificateValidator!.ValidateChain(received.Encoded, _serverApplicationUri!, Endpoint.Host, _serverSecurityPolicyUri!);
                }
                if (_identity != null)
                {
                    _identity.Policy.ValidateSessionNonce(created.ServerNonce);
                    var serverProof = SessionProof(true, false, _identity.Encoded, created.ServerCertificate, nonce, created.ServerNonce);
                    _identity.Policy.VerifyApplication(_serverIdentity!.Certificate, created.ServerSignature, serverProof.Prefix.Span, serverProof.Nonce.Span);
                    var clientProof = SessionProof(false, false, _identity.Encoded, created.ServerCertificate, nonce, created.ServerNonce);
                    clientSignature = _identity.Policy.SignApplication(_identity.Certificate, clientProof.Prefix.Span, clientProof.Nonce.Span);
                }
                transport = _createTransport(created.AuthenticationToken, _options.Transport);
                if (_userCertificate != null)
                {
                    UaCertificateValidator.ValidateUserIdentity(_userCertificate, _options.Transport.TimeProvider.GetUtcNow(), _certificatePolicy!);
                    var userProof = _identity == null
                        ? UaSessionSignatureData.CreateUnsecuredUser(_certificatePolicy!, created.ServerCertificate, nonce, created.ServerNonce)
                        : SessionProof(false, true, _identity.Encoded, created.ServerCertificate, nonce, created.ServerNonce);
                    userSignature = _certificatePolicy!.SignApplication(_userCertificate, userProof.Prefix.Span, userProof.Nonce.Span);
                    encodedIdentity = UaMessageEncoding.EncodeExtension(new X509IdentityToken
                    {
                        PolicyId = confirmed.PolicyId,
                        CertificateData = _userCertificate.RawDataMemory.ToArray()
                    });
                }
                else if (_userName == null)
                    encodedIdentity = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = confirmed.PolicyId });
                else
                {
                    var credentials = new UaUserNameIdentity { UserName = _userName, PasswordUtf8 = _password! };
                    identity = _identity == null ? UaUserNameToken.Plaintext(credentials, confirmed.PolicyId, MessageSecurityMode.SignAndEncrypt)
                        : _identity.Policy.EncryptUserName(credentials, confirmed, _identity.Certificate, _identity.Encoded,
                            _serverIdentity!.Certificate, created.ServerNonce, MessageSecurityMode.SignAndEncrypt,
                            _identity.Policy.ReadUserNameKey(created.ResponseHeader.AdditionalHeader, _serverIdentity.Certificate), _options.Transport.TimeProvider);
                    encodedIdentity = UaMessageEncoding.EncodeExtension(identity);
                }
                var activated = await transport.ActivateSessionAsync(new ActivateSessionRequest
                {
                    LocaleIds = _options.PreferredLocales,
                    UserIdentityToken = encodedIdentity,
                    ClientSignature = clientSignature,
                    UserTokenSignature = userSignature
                }, linked.Token).ConfigureAwait(false);
                try
                {
                    ValidateActivationResponse(new() { UserIdentityToken = encodedIdentity }, activated, created.ServerNonce);
                    activation = new(created, nonce, clientCertificate, confirmed, Endpoint, _options.ApplicationUri,
                        _securityMode, _identity?.Policy.Uri ?? UaSecurityPolicies.None);
                    activation.Update(activated);
                }
                finally { if (activated.ServerNonce != null) CryptographicOperations.ZeroMemory(activated.ServerNonce); }
                linked.Token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_stopped, this);
                    Volatile.Write(ref _session, new(transport, created, activated.ResponseHeader.ServiceResult, activation));
                    activation = null;
                    SessionContextChanged?.Invoke();
                }
                if (created.ServerNonce != null) CryptographicOperations.ZeroMemory(created.ServerNonce);
                _pendingCleanup = default;
                transport = null;
                created = null;
            }
            catch (OperationCanceledException error)
            {
                throw NormalizeCancellation(error, cancellationToken);
            }
            finally
            {
                if (nonce != null) CryptographicOperations.ZeroMemory(nonce);
                if (identity?.Password != null) CryptographicOperations.ZeroMemory(identity.Password);
                if (encodedIdentity.Body != null) CryptographicOperations.ZeroMemory(encodedIdentity.Body);
                if (created?.ServerNonce != null) CryptographicOperations.ZeroMemory(created.ServerNonce);
                activation?.Dispose();
                try
                {
                    if (created != null && !created.AuthenticationToken.IsNull)
                        if (await TryCloseRemoteAsync(created.AuthenticationToken, linked.Token).ConfigureAwait(false)) _pendingCleanup = default;
                    if (transport != null) await transport.DisposeAsync().ConfigureAwait(false);
                }
                finally { if (entered) _lifecycle.Release(); }
            }
        }
        finally { ExitOperation(); }
    }

    /// <summary>用构造时固定的身份重新激活原会话，自动签署最新挑战；不会重新创建Session或重放业务请求。</summary>
    public ValueTask<ActivateSessionResponse> ReactivateSessionAsync(CancellationToken cancellationToken = default)
        => ReactivateIdentityAsync(null, cancellationToken);

    /// <summary>原用户名会话可显式使用新账户或密码，输入在等待前复制且调用结束清零，不替换构造时的初始配置。</summary>
    public ValueTask<ActivateSessionResponse> ReactivateSessionAsync(UaUserNameIdentity userIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIdentity);
        ArgumentException.ThrowIfNullOrEmpty(userIdentity.UserName);
        if (_userName == null)
            throw new InvalidOperationException("The HTTPS session was not configured for a username identity.");
        if (userIdentity.PasswordUtf8.Length > UaUserNameToken.MaximumPasswordLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        return ReactivateIdentityAsync(userIdentity, cancellationToken);
    }

    /// <summary>便利入口和泛型激活共同计入全局容量；显式密码在第一个异步等待前固定，不借用外部可变缓冲。</summary>
    private async ValueTask<ActivateSessionResponse> ReactivateIdentityAsync(UaUserNameIdentity? replacement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UaHttpsSessionState session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            session = _session ?? throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS session is not active.");
            EnterOperation();
        }
        byte[]? password = null;
        try
        {
            var identity = replacement;
            if (identity != null)
            {
                password = identity.PasswordUtf8.ToArray();
                identity = new() { UserName = identity.UserName, PasswordUtf8 = password };
            }
            return await ActivateCoreAsync(session, null, UaProtocolCodec.ReadActivateSessionResponse, identity, cancellationToken,
                static response => (ActivateSessionResponse)response).ConfigureAwait(false);
        }
        finally
        {
            if (password != null) CryptographicOperations.ZeroMemory(password);
            ExitOperation();
        }
    }

    /// <summary>先退休本地认证并排空原请求，再关闭远端会话及订阅；无活动会话时不发送请求。</summary>
    public async ValueTask CloseSessionAsync(CancellationToken cancellationToken = default)
    {
        try { await this.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken).ConfigureAwait(false); }
        catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid)
        {
        }
    }

    /// <summary>捕获一次多步骤操作的原逻辑会话；关闭或切换后句柄明确失败。</summary>
    public IUaServiceTransport CaptureSession()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            return new UaHttpsSessionTransport(this, _session ?? throw new UaException(UaStatusCodes.BadSessionClosed, "There is no active HTTPS session to capture."));
        }
    }

    /// <summary>普通服务自动使用当前会话；发现可在创建前执行，创建必须通过托管生命周期入口。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => InvokeSessionAsync(request, decoder, null, cancellationToken);

    /// <summary>源生成服务直接传递JSON完整模型转换器，仍共用原会话、激活及关闭的准入和生命周期。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(responseConverter);
        return InvokeSessionAsync(request, decoder, null, cancellationToken, responseConverter);
    }

    /// <summary>准入时固定会话引用，迟到失效只退休原代次；普通通信失败保留逻辑Session。</summary>
    internal async ValueTask<T> InvokeSessionAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        UaHttpsSessionState? expectedSession, CancellationToken cancellationToken, Func<IUaServiceResponse, T>? responseConverter = null) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decoder);
        cancellationToken.ThrowIfCancellationRequested();
        if (request is OpenSecureChannelRequest or CloseSecureChannelRequest)
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "HTTPS uses TLS instead of UASC channel services.");
        if (request is CreateSessionRequest)
            throw new InvalidOperationException("Use OpenSessionAsync to create a managed HTTPS session.");
        if (request is CloseSessionRequest)
            return await CloseCoreAsync(request, decoder, expectedSession, cancellationToken, responseConverter).ConfigureAwait(false);
        var discovery = request is GetEndpointsRequest or FindServersRequest or FindServersOnNetworkRequest or RegisterServerRequest or RegisterServer2Request;
        UaHttpsSessionState? session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            session = _session;
            if (expectedSession != null && !ReferenceEquals(session, expectedSession))
                throw new UaException(UaStatusCodes.BadSessionClosed, "The captured HTTPS session is no longer active.");
            if (!discovery && session == null)
                throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS session is not active.");
            EnterOperation();
        }
        try
        {
            if (discovery)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
                try { return await _management.InvokeAuthenticatedAsync(request, decoder, default, linked.Token, responseConverter).ConfigureAwait(false); }
                catch (OperationCanceledException error) { throw NormalizeCancellation(error, cancellationToken); }
            }
            try
            {
                if (request is ActivateSessionRequest activation)
                    return await ActivateCoreAsync(session!, activation, decoder, null, cancellationToken, responseConverter).ConfigureAwait(false);
                var response = responseConverter == null
                    ? await session!.Transport.InvokeAsync(request, decoder, cancellationToken).ConfigureAwait(false)
                    : await session!.Transport.InvokeAsync(request, decoder, responseConverter, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!ReferenceEquals(_session, session))
                        throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS session retired before the response was delivered.");
                }
                return response;
            }
            catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid)
            {
                RetireSession(session!);
                await session!.Transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { ExitOperation(); }
    }

    /// <summary>所有激活按生命周期串行消费最新挑战；成功响应损坏或通信结果未知时退休原认证，后继创建前先清理原Token。</summary>
    private async ValueTask<T> ActivateCoreAsync<T>(UaHttpsSessionState session, ActivateSessionRequest? supplied,
        UaResponseDecoder<T> decoder, UaUserNameIdentity? replacement, CancellationToken cancellationToken,
        Func<IUaServiceResponse, T>? responseConverter = null) where T : IUaServiceResponse
    {
        var timeout = _options.Transport.OperationTimeout;
        if (supplied?.RequestHeader is { TimeoutHint: > 0 } header && header.TimeoutHint < timeout.TotalMilliseconds)
            timeout = TimeSpan.FromMilliseconds(header.TimeoutHint);
        using var deadline = new CancellationTokenSource(timeout, _options.Transport.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _shutdown.Token);
        var entered = false;
        var invoked = false;
        var received = false;
        ActivateSessionRequest? owned = null;
        UserNameIdentityToken? userToken = null;
        try
        {
            await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            UaSessionRecovery activation;
            lock (_gate)
            {
                if (!ReferenceEquals(session, _session))
                    throw new UaException(UaStatusCodes.BadSessionClosed, "The captured HTTPS session is no longer active.");
                activation = session.Activation.Clone();
            }
            using (activation)
            {
                if (_serverIdentity != null)
                    _certificateValidator!.ValidateChain(activation.Metadata.ServerCertificate, _serverApplicationUri!, Endpoint.Host, _serverSecurityPolicyUri!);
                var request = supplied ?? (owned = CreateActivationRequest(activation, replacement, out userToken));
                linked.Token.ThrowIfCancellationRequested();
                invoked = true;
                var response = responseConverter == null
                    ? await session.Transport.InvokeAsync(request, decoder, linked.Token).ConfigureAwait(false)
                    : await session.Transport.InvokeAsync(request, decoder, responseConverter, linked.Token).ConfigureAwait(false);
                received = true;
                if (response is not ActivateSessionResponse activated)
                    throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS activation response has an unexpected service type.");
                ValidateActivationResponse(request, activated, activation.Metadata.ServerNonce);
                lock (_gate)
                {
                    if (!ReferenceEquals(_session, session))
                        throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS session retired before activation completed.");
                    session.Activation.Update(activated);
                    Volatile.Write(ref session.ActivationStatus, activated.ResponseHeader.ServiceResult);
                }
                return response;
            }
        }
        catch (Exception error)
        {
            var closed = error is UaException { StatusCode: UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid };
            if (entered && (closed || received || invoked && !IsActivationRejection(error)))
            {
                lock (_gate)
                {
                    RetireSession(session);
                    if (!closed) _pendingCleanup = session.AuthenticationToken;
                }
                await session.Transport.DisposeAsync().ConfigureAwait(false);
            }
            if (error is OperationCanceledException canceled) throw NormalizeCancellation(canceled, cancellationToken);
            throw;
        }
        finally
        {
            if (userToken?.Password != null) CryptographicOperations.ZeroMemory(userToken.Password);
            if (owned?.UserIdentityToken.Body != null) CryptographicOperations.ZeroMemory(owned.UserIdentityToken.Body);
            if (entered) _lifecycle.Release();
        }
    }

    /// <summary>便利激活只选择原会话广告的身份策略，应用与用户分别签名，ECC密码使用最近验证的临时公钥。</summary>
    private ActivateSessionRequest CreateActivationRequest(UaSessionRecovery activation, UaUserNameIdentity? replacement, out UserNameIdentityToken? userToken)
    {
        userToken = null;
        var metadata = activation.Metadata;
        var signature = new SignatureData();
        if (_identity != null)
        {
            var proof = SessionProof(false, false, activation.ClientCertificate, metadata.ServerCertificate, activation.ClientNonce, metadata.ServerNonce);
            signature = _identity.Policy.SignApplication(_identity.Certificate, proof.Prefix.Span, proof.Nonce.Span);
        }
        var userSignature = new SignatureData();
        IUaEncodable identity;
        if (_userCertificate != null)
        {
            UaCertificateValidator.ValidateUserIdentity(_userCertificate, _options.Transport.TimeProvider.GetUtcNow(), _certificatePolicy!);
            var proof = _identity == null
                ? UaSessionSignatureData.CreateUnsecuredUser(_certificatePolicy!, metadata.ServerCertificate, activation.ClientNonce, metadata.ServerNonce)
                : SessionProof(false, true, activation.ClientCertificate, metadata.ServerCertificate, activation.ClientNonce, metadata.ServerNonce);
            userSignature = _certificatePolicy!.SignApplication(_userCertificate, proof.Prefix.Span, proof.Nonce.Span);
            identity = new X509IdentityToken { PolicyId = activation.TokenPolicy.PolicyId, CertificateData = _userCertificate.RawDataMemory.ToArray() };
        }
        else if (_userName != null)
        {
            var credentials = replacement ?? new UaUserNameIdentity { UserName = _userName, PasswordUtf8 = _password! };
            userToken = _identity == null ? UaUserNameToken.Plaintext(credentials, activation.TokenPolicy.PolicyId, MessageSecurityMode.SignAndEncrypt)
                : _identity.Policy.EncryptUserName(credentials, activation.TokenPolicy, _identity.Certificate, activation.ClientCertificate,
                    _serverIdentity!.Certificate, metadata.ServerNonce, MessageSecurityMode.SignAndEncrypt,
                    _identity.Policy.ReadUserNameKey(metadata.ResponseHeader.AdditionalHeader, _serverIdentity.Certificate), _options.Transport.TimeProvider);
            identity = userToken;
        }
        else identity = new AnonymousIdentityToken { PolicyId = activation.TokenPolicy.PolicyId };
        return new()
        {
            RequestHeader = new() { AdditionalHeader = _userName == null ? default : _identity?.Policy.UserNameKeyRequest ?? default },
            LocaleIds = _options.PreferredLocales,
            ClientSignature = signature,
            UserTokenSignature = userSignature,
            UserIdentityToken = UaMessageEncoding.EncodeExtension(identity)
        };
    }

    /// <summary>最新挑战和ECC用户名公钥均须验证后才发布，不能保留成功包络中的损坏证明作为后继输入。</summary>
    private void ValidateActivationResponse(ActivateSessionRequest request, ActivateSessionResponse response, byte[]? previousNonce)
    {
        var policy = _identity?.Policy ?? _certificatePolicy;
        if (policy == null) return;
        policy.ValidateSessionNonce(response.ServerNonce, previousNonce);
        if (_identity != null && request.UserIdentityToken.EncodingId == new UaNodeId(UaBinaryEncodingIds.UserNameIdentityToken))
            policy.ReadUserNameKey(response.ResponseHeader.AdditionalHeader, _serverIdentity!.Certificate);
    }

    /// <summary>经典策略沿原线上链，增强策略分别签入真实TLS双叶、应用叶和创建时客户端挑战，不使用虚假UASC摘要。</summary>
    private UaSessionSignatureData SessionProof(bool server, bool user, ReadOnlyMemory<byte> clientCertificate,
        ReadOnlyMemory<byte> serverCertificate, ReadOnlyMemory<byte> clientNonce, ReadOnlyMemory<byte> serverNonce)
        => UaSessionSignatureData.CreateHttps(_identity!.Policy, server, user, _tlsBinding?.ClientCertificate ?? ReadOnlyMemory<byte>.Empty,
            _identity.Policy.AuthenticatedEncryption ? _tlsBinding!.ServerCertificate : ReadOnlyMemory<byte>.Empty,
            clientCertificate, serverCertificate, clientNonce, serverNonce);

    /// <summary>明确的协议认证拒绝没有提交新身份；通信失败和损坏成功响应不在此集合，必须停止使用不确定认证。</summary>
    private static bool IsActivationRejection(Exception error)
        => error is UaException
        {
            StatusCode: UaStatusCodes.BadIdentityTokenInvalid or UaStatusCodes.BadIdentityTokenRejected
            or UaStatusCodes.BadUserAccessDenied or UaStatusCodes.BadUserSignatureInvalid or UaStatusCodes.BadApplicationSignatureInvalid
            or UaStatusCodes.BadNonceInvalid or UaStatusCodes.BadSecurityPolicyRejected or UaStatusCodes.BadCertificateInvalid
            or UaStatusCodes.BadCertificateUriInvalid or UaStatusCodes.BadCertificateUntrusted or UaStatusCodes.BadCertificateTimeInvalid
        };

    /// <summary>显式关闭也绑定原会话，等待门和排空期间的取消计入调用方的总预算。</summary>
    private async ValueTask<T> CloseCoreAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        UaHttpsSessionState? expectedSession, CancellationToken cancellationToken, Func<IUaServiceResponse, T>? responseConverter = null) where T : IUaServiceResponse
    {
        UaHttpsSessionState session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            session = _session ?? throw new UaException(UaStatusCodes.BadSessionClosed, "The HTTPS session is not active.");
            if (expectedSession != null && !ReferenceEquals(session, expectedSession))
                throw new UaException(UaStatusCodes.BadSessionClosed, "The captured HTTPS session is no longer active.");
            EnterOperation();
        }
        try
        {
            var timeout = _options.Transport.OperationTimeout;
            if (request.RequestHeader is { TimeoutHint: > 0 } header && header.TimeoutHint < timeout.TotalMilliseconds)
                timeout = TimeSpan.FromMilliseconds(header.TimeoutHint);
            using var deadline = new CancellationTokenSource(timeout, _options.Transport.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _shutdown.Token);
            var entered = false;
            try
            {
                await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
                entered = true;
                lock (_gate)
                {
                    if (!ReferenceEquals(session, _session))
                        throw new UaException(UaStatusCodes.BadSessionClosed, "The captured HTTPS session is no longer active.");
                    RetireSession(session);
                    _pendingCleanup = session.AuthenticationToken;
                }
                await session.Transport.DisposeAsync().ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    var result = await _management.InvokeAuthenticatedAsync(request, decoder, session.AuthenticationToken, linked.Token, responseConverter).ConfigureAwait(false);
                    _pendingCleanup = default;
                    return result;
                }
                catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid)
                {
                    _pendingCleanup = default;
                    throw;
                }
            }
            catch (OperationCanceledException error) { throw NormalizeCancellation(error, cancellationToken); }
            finally { if (entered) _lifecycle.Release(); }
        }
        finally { ExitOperation(); }
    }

    /// <summary>精确匹配实际HTTPS地址、应用链、显式策略与用户身份，不能降级或重新拨号到响应URL。</summary>
    private UserTokenPolicy SelectToken(EndpointDescription[]? endpoints, out string applicationUri)
    {
        var type = _userCertificate != null ? UserTokenType.Certificate : _userName == null ? UserTokenType.Anonymous : UserTokenType.UserName;
        var mode = _securityMode;
        var policy = _identity?.Policy.Uri ?? UaSecurityPolicies.None;
        var profile = _transportProfile;
        foreach (var endpoint in endpoints ?? Array.Empty<EndpointDescription>())
        {
            if (endpoint == null || !Uri.TryCreate(endpoint.EndpointUrl, UriKind.Absolute, out var address) || address != Endpoint
                || endpoint.TransportProfileUri != profile || endpoint.SecurityMode != mode
                || endpoint.SecurityPolicyUri != policy || string.IsNullOrEmpty(endpoint.Server?.ApplicationUri)) continue;
            if (_serverIdentity != null)
            {
                if (endpoint.Server.ApplicationUri != _serverApplicationUri) continue;
                using var advertised = UaCertificateChain.Read(endpoint.ServerCertificate);
                if (!advertised.Certificate.RawDataMemory.Span.SequenceEqual(_serverIdentity!.Certificate.RawDataMemory.Span)) continue;
            }
            foreach (var token in endpoint.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>())
            {
                if (token == null || token.TokenType != type || string.IsNullOrEmpty(token.PolicyId)
                    || (string.IsNullOrEmpty(token.SecurityPolicyUri)
                        ? type == UserTokenType.Certificate && _certificatePolicy!.Uri != policy
                        : token.SecurityPolicyUri != (type == UserTokenType.Anonymous ? UaSecurityPolicies.None
                            : type == UserTokenType.Certificate ? _certificatePolicy!.Uri : policy))) continue;
                applicationUri = endpoint.Server.ApplicationUri;
                return token;
            }
        }
        throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The server did not offer the requested HTTPS application and user identity policies.");
    }

    /// <summary>引用比较确保旧失败不能清除后继会话，失效通知与状态发布处于同一转换边界。</summary>
    private void RetireSession(UaHttpsSessionState session)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, session)) return;
            Volatile.Write(ref _session, null);
            session.Activation.Dispose();
            SessionContextChanged?.Invoke();
        }
    }

    /// <summary>全局容量同时约束发现、业务及生命周期门等待，不建立无界后台队列。</summary>
    private void EnterOperation()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_active >= _options.Transport.MaximumPendingRequests)
                throw new UaException(UaStatusCodes.BadTooManyOperations, "The managed HTTPS pending request capacity has been reached.");
            _active++;
        }
    }

    /// <summary>失败、取消及清理均归还同一个准入名额，最后一个退出者完成停止排空。</summary>
    private void ExitOperation()
    {
        lock (_gate)
        {
            _active--;
            if (_active == 0) _drained?.TrySetResult();
        }
    }

    /// <summary>区分调用方取消、停止及总预算到期，低层阶段不能把内部期限伪装成调用方取消。</summary>
    private Exception NormalizeCancellation(OperationCanceledException error, CancellationToken caller)
    {
        if (caller.IsCancellationRequested) return new OperationCanceledException("The managed HTTPS operation was canceled by its caller.", error, caller);
        return new UaException(_shutdown.IsCancellationRequested ? UaStatusCodes.BadConnectionClosed : UaStatusCodes.BadRequestTimeout,
            "The managed HTTPS operation stopped before completion.", error);
    }

    /// <summary>失败激活和停止尽力删除已知远端会话，清理失败不替代原业务失败；不重放业务请求。</summary>
    private async ValueTask<bool> TryCloseRemoteAsync(UaNodeId token, CancellationToken cancellationToken)
    {
        try
        {
            await CloseRemoteAsync(token, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is UaException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>清理已退休身份时把明确关闭视为完成，其余故障保留给后继尝试，不能不断累积悬挂Session。</summary>
    private async ValueTask CloseRemoteAsync(UaNodeId token, CancellationToken cancellationToken)
    {
        try
        {
            await _management.CloseSessionAsync(new CloseSessionRequest
            {
                RequestHeader = new() { AuthenticationToken = token },
                DeleteSubscriptions = true
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSessionClosed or UaStatusCodes.BadSessionIdInvalid)
        {
        }
    }

    /// <summary>停止准入与发布，取消并等待全部已开始的工作；密码清零与资源释放只执行一次。</summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task drain;
        UaHttpsSessionState? session;
        lock (_gate)
        {
            if (_stopCompletion != null) return new(_stopCompletion.Task);
            _stopped = true;
            completion = _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session = _session;
            if (session != null) RetireSession(session);
            drain = _active == 0 ? Task.CompletedTask : (_drained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        _ = CompleteStopAsync(completion, drain, session);
        return new(completion.Task);
    }

    /// <summary>取消回调失败也先排空；最后在独立有限预算内关闭远端，不释放借用的连接池。</summary>
    private async Task CompleteStopAsync(TaskCompletionSource completion, Task drain, UaHttpsSessionState? session)
    {
        Exception? failure = null;
        try { await _shutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        try { if (session != null) await session.Transport.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { failure ??= error; }
        await drain.ConfigureAwait(false);
        try
        {
            if (session != null) await TryCloseRemoteAsync(session.AuthenticationToken, CancellationToken.None).ConfigureAwait(false);
            if (!_pendingCleanup.IsNull && (session == null || _pendingCleanup != session.AuthenticationToken))
                await TryCloseRemoteAsync(_pendingCleanup, CancellationToken.None).ConfigureAwait(false);
            _pendingCleanup = default;
            await _management.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failure ??= error; }
        finally
        {
            if (_password != null) CryptographicOperations.ZeroMemory(_password);
            _userCertificate?.Dispose();
            _serverIdentity?.Dispose();
            _identity?.Dispose();
            _lifecycle.Dispose();
            _shutdown.Dispose();
        }
        if (failure == null) completion.TrySetResult();
        else completion.TrySetException(failure);
    }
}
