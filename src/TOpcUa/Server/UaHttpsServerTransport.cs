using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// HTTPS宿主的固定Binary或Compact JSON服务入口；逻辑通道绑定本实例，Session及业务状态仍由同一个UaServer拥有。
/// 宿主必须在验证HTTPS、POST、路径及媒体类型后调用，不得将明文HTTP或客户端自述的TLS标记传入。
/// </summary>
public sealed class UaHttpsServerTransport : IAsyncDisposable
{
    /// <summary>Part6的HTTPS Binary传输标识，不携带UASC消息头或安全通道服务。</summary>
    public const string TransportProfileUri = "http://opcfoundation.org/UA-Profile/Transport/https-uabinary";

    /// <summary>Part6的现代Compact JSON映射，UA模式为None且TLS提供消息保护。</summary>
    public const string JsonTransportProfileUri = "http://opcfoundation.org/UA-Profile/Transport/https-uajson";

    /// <summary>HTTP请求与响应的标准Binary媒体类型。</summary>
    public const string ContentType = "application/octet-stream";

    /// <summary>现代UA JSON消息的准确媒体类型，不能接受普通application/json替代。</summary>
    public const string JsonContentType = "application/opcua+uajson";

    /// <summary>Part6在HTTP内容头中选择端点安全策略的字段名称。</summary>
    public const string SecurityPolicyHeader = "OPCUA-SecurityPolicy";

    /// <summary>未知长度正文的初始租约，后续只按消息上限有界增长。</summary>
    private const int InitialBodyCapacity = 4096;

    /// <summary>WSS 消息入口固定真实子协议 profile，服务与 Session 仍由原消息核心执行。</summary>
    private readonly string? _webSocketProfile;

    /// <summary>服务运行时及逻辑会话目录的唯一所有者。</summary>
    private readonly UaServer _server;

    /// <summary>准入、停止与活动上下文快照共用的短锁，不在锁内读写宿主流。</summary>
    private readonly object _gate = new();

    /// <summary>仅保留尚未退出的请求上下文，用于同会话Cancel服务和停止排空。</summary>
    private readonly HashSet<UaServerConnection> _connections = new();

    /// <summary>取消宿主仍未完成的正文、服务及响应，不释放宿主拥有的流。</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>包括尚未完成解码的请求数量，活动上下文集合不能代替完整准入预算。</summary>
    private int _active;

    /// <summary>仅显式启用无会话业务才创建来源索引，最后一个请求退出时移除地址，不随历史访问增长。</summary>
    private readonly Dictionary<string, int>? _sessionlessPeers;

    /// <summary>认证验证、业务和发送期间共同计数；所有归还均发生在原请求最终退出时。</summary>
    private int _sessionlessActive;

    /// <summary>停止后立即拒绝新增正文读取。</summary>
    private bool _stopping;

    /// <summary>最后一个请求退出时完成，重复释放共同等待同一次排空。</summary>
    private TaskCompletionSource? _drained;

    /// <summary>重复停止共享完整释放任务，取消回调抛错也先等待实际请求退出。</summary>
    private Task? _disposeTask;

    /// <summary>固定且已验证的配置快照，运行期间不能由调用方替换限额对象。</summary>
    internal UaHttpsServerTransportOptions Options { get; }

    /// <summary>None端点独立启用的证书用户签名计划，不使自述应用URI获得应用证明。</summary>
    internal UaSecurityPolicy? CertificateUserPolicy { get; }

    /// <summary>实际发布的HTTPS地址；响应始终使用此地址，不信任HTTP Host或请求体中的端点自述。</summary>
    public Uri Endpoint { get; }

    /// <summary>宿主据此从真实TLS连接取得客户端证书，None入口不请求额外客户端身份。</summary>
    public bool RequiresClientCertificate => Options.RequireClientCertificate;

    /// <summary>宿主在读取正文前使用入口固定媒体类型，成功响应保持相同编码。</summary>
    public string MediaType => Options.ServiceMapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ContentType
        : Options.MessageEncoding == UaServiceMessageEncoding.Json ? JsonContentType : ContentType;

    /// <summary>广告、角色匹配与会话恢复都使用入口固定的实际传输Profile。</summary>
    public string ProfileUri => _webSocketProfile ?? (Options.ServiceMapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ProfileUri
        : Options.MessageEncoding == UaServiceMessageEncoding.Json ? JsonTransportProfileUri : TransportProfileUri);

    /// <summary>宿主按此固定映射解释请求目标，不从客户端媒体头临时切换监听器合同。</summary>
    public UaHttpServiceMapping ServiceMapping => Options.ServiceMapping;

    /// <summary>插件和源生成文档共同使用的固定路由选择，不允许由请求头改变。</summary>
    public UaWebApiServiceSet WebApiServiceSet => Options.WebApiServiceSet;

    /// <summary>文档入口仅在本宿主显式配置后公开，运行时不探测或推断部署路径。</summary>
    public bool ExposesOpenApiDocument => Options.ExposeOpenApiDocument;

    /// <summary>宿主借用对应的静态文档，不为每次HTTP获取重新遍历类型或构建schema。</summary>
    public ReadOnlySpan<byte> OpenApiDocument => Options.WebApiServiceSet == UaWebApiServiceSet.Sessionless
        ? Options.IncludeOpenApiSchemas ? UaWebApiCatalog.SessionlessOpenApiDocumentWithSchemas : UaWebApiCatalog.SessionlessOpenApiDocument
        : Options.IncludeOpenApiSchemas ? UaWebApiCatalog.OpenApiDocumentWithSchemas : UaWebApiCatalog.OpenApiDocument;

    /// <summary>仅由服务器启动入口创建；TLS监听器和证书配置继续归外部宿主。</summary>
    internal UaHttpsServerTransport(UaServer server, string endpointUrl, UaHttpsServerTransportOptions options, string? webSocketProfile = null)
    {
        _server = server;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Limits);
        options.Sessionless?.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumPendingRequests, 1);
        if (options.OperationTimeout <= TimeSpan.Zero || options.OperationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS operation timeout must fit a positive timer interval.");
        if (options.MessageEncoding is not (UaServiceMessageEncoding.Binary or UaServiceMessageEncoding.Json))
            throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS message encoding is invalid.");
        if (options.MessageEncoding == UaServiceMessageEncoding.Json && options.RequireClientCertificate)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "HTTPS JSON requires MessageSecurityMode None instead of UA application security.");
        if (webSocketProfile != null && (webSocketProfile is not (UaWebSocketProfiles.UaJsonTransport or UaWebSocketProfiles.OpenApiTransport)
            || options.MessageEncoding != UaServiceMessageEncoding.Json || options.ServiceMapping != UaHttpServiceMapping.Message))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The WSS JSON mapping requires its exact None/JSON message profile.");
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpoint)
            || (webSocketProfile != null ? endpoint.Scheme is not ("wss" or "opc.wss") : endpoint.Scheme != Uri.UriSchemeHttps)
            || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("The absolute endpoint does not match its TLS message transport.", nameof(endpointUrl));
        if (options.ServiceMapping is not (UaHttpServiceMapping.Message or UaHttpServiceMapping.WebApi)
            || options.ServiceMapping == UaHttpServiceMapping.WebApi && (options.MessageEncoding != UaServiceMessageEncoding.Json || endpoint.Query.Length != 0)
            || options.ExposeOpenApiDocument && options.ServiceMapping != UaHttpServiceMapping.WebApi
            || options.IncludeOpenApiSchemas && !options.ExposeOpenApiDocument)
            throw new ArgumentException("WebApi requires JSON and a service root without a query; only WebApi can expose its OpenAPI document.", nameof(options));
        if (options.WebApiServiceSet is not (UaWebApiServiceSet.AllServices or UaWebApiServiceSet.Sessionless)
            || options.WebApiServiceSet == UaWebApiServiceSet.Sessionless && (options.ServiceMapping != UaHttpServiceMapping.WebApi || options.Sessionless == null))
            throw new ArgumentException("The sessionless WebApi service set requires WebApi mapping and explicit sessionless options.", nameof(options));
        Endpoint = endpoint;
        _webSocketProfile = webSocketProfile;
        if (options.UserCertificateSecurityPolicyUri != null)
        {
            if (options.RequireClientCertificate || server.Security == null || server.UserCertificateAuthentication == null)
                throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "A None/TLS certificate user policy requires server application security and user authentication without mutual TLS.");
            CertificateUserPolicy = UaSecurityPolicy.Resolve(options.UserCertificateSecurityPolicyUri);
        }
        if (options.RequireClientCertificate && (server.Security == null
            || server.Security.SecurityMode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt)
            || UaSecurityPolicy.Resolve(server.Security.SecurityPolicyUri).AuthenticatedEncryption && options.TlsServerCertificate.IsEmpty
                && server.Configuration?.HttpsTrustList == null))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "HTTPS mutual TLS requires an explicit Sign or SignAndEncrypt policy and its enhanced TLS server binding.");
        if (!options.TlsServerCertificate.IsEmpty)
        {
            using var tlsServer = UaCertificateChain.Read(options.TlsServerCertificate);
            if (!tlsServer.Certificate.RawDataMemory.Span.SequenceEqual(options.TlsServerCertificate.Span))
                throw new UaException(UaStatusCodes.BadCertificateInvalid, "The HTTPS TLS server identity must contain exactly one leaf certificate.");
        }
        Options = options with { TlsServerCertificate = options.TlsServerCertificate.ToArray() };
        if (options.Sessionless != null) _sessionlessPeers = new(StringComparer.Ordinal);
    }

    /// <summary>分别广告应用模式和用户策略；None端点发布用户签名所需服务器证书但不授予客户端应用证明。</summary>
    internal EndpointDescription DescribeEndpoint(UaApplicationIdentity? requestIdentity = null)
    {
        using var owned = (Options.RequireClientCertificate || CertificateUserPolicy != null) && requestIdentity == null ? _server.CopyIdentity() : null;
        var identity = requestIdentity ?? owned;
        var policy = Options.RequireClientCertificate ? identity!.Policy.Uri : UaSecurityPolicies.None;
        var userName = _server.UserNameValidator != null || _server.UserManagement != null;
        var certificate = identity != null && _server.UserCertificateAuthentication != null;
        var tokens = new UserTokenPolicy[(Options.AllowAnonymous ? 1 : 0) + (userName ? 1 : 0) + (certificate ? 1 : 0)];
        var index = 0;
        if (Options.AllowAnonymous) tokens[index++] = new() { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous, SecurityPolicyUri = UaSecurityPolicies.None };
        if (userName) tokens[index++] = new() { PolicyId = "username", TokenType = UserTokenType.UserName, SecurityPolicyUri = policy };
        if (certificate) tokens[index] = new() { PolicyId = "certificate", TokenType = UserTokenType.Certificate, SecurityPolicyUri = CertificateUserPolicy?.Uri ?? policy };
        return new EndpointDescription
        {
            EndpointUrl = Endpoint.AbsoluteUri,
            Server = new ApplicationDescription
            {
                ApplicationUri = _server.ApplicationUri,
                ProductUri = _server.Information.ProductUri,
                ApplicationName = new UaLocalizedText(_server.Information.ProductName),
                ApplicationType = ApplicationType.Server,
                DiscoveryUrls = new[] { Endpoint.AbsoluteUri }
            },
            ServerCertificate = identity == null ? null : identity.Encoded.AsSpan().ToArray(),
            SecurityMode = Options.RequireClientCertificate ? _server.Security!.SecurityMode : MessageSecurityMode.None,
            SecurityPolicyUri = policy,
            TransportProfileUri = ProfileUri,
            UserIdentityTokens = tokens
        };
    }

    /// <summary>
    /// 消费一次宿主已准入的HTTPS请求；正文与响应流仍归宿主，响应回调只能在借用期间使用正文内存。
    /// 不自动重放失败服务；调用方取消不能撤销已经提交的Write或Call副作用。
    /// </summary>
    public ValueTask ProcessAsync(Stream requestBody, long? contentLength, string? securityPolicyUri,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeResponse, CancellationToken cancellationToken = default)
        => ProcessAsync(requestBody, contentLength, securityPolicyUri, writeResponse, ReadOnlyMemory<byte>.Empty, cancellationToken);

    /// <summary>借用可信HTTPS宿主取得的真实TLS客户端叶，直到响应完成；任何请求头、自述证书或代理标记均不能作为此参数来源。</summary>
    public ValueTask ProcessAsync(Stream requestBody, long? contentLength, string? securityPolicyUri,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeResponse, ReadOnlyMemory<byte> tlsClientCertificate,
        CancellationToken cancellationToken = default, uint requestDataTypeId = 0, UaJsonEncodingOptions? jsonOptions = null,
        UaHttpsRequestContext requestContext = default)
        => ProcessCoreAsync(requestBody, contentLength, securityPolicyUri, writeResponse, tlsClientCertificate,
            cancellationToken, requestDataTypeId, jsonOptions, requestContext);

    /// <summary>借用WSS已收齐的独占正文直到服务和响应退出，清零仍由连接所有者负责。</summary>
    public ValueTask ProcessMessageAsync(byte[] requestBody,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeResponse, ReadOnlyMemory<byte> tlsClientCertificate,
        CancellationToken cancellationToken, UaHttpsRequestContext requestContext)
        => ProcessCoreAsync(requestBody, null, null, writeResponse, tlsClientCertificate,
            cancellationToken, 0, null, requestContext);

    /// <summary>两个类型化入口只传入流或独占字节数组，共用准入、期限、身份验证和排空。</summary>
    private async ValueTask ProcessCoreAsync(object requestBody, long? contentLength,
        string? securityPolicyUri, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> writeResponse,
        ReadOnlyMemory<byte> tlsClientCertificate, CancellationToken cancellationToken, uint requestDataTypeId,
        UaJsonEncodingOptions? jsonOptions, UaHttpsRequestContext requestContext)
    {
        ArgumentNullException.ThrowIfNull(requestBody);
        ArgumentNullException.ThrowIfNull(writeResponse);
        cancellationToken.ThrowIfCancellationRequested();
        if ((Options.ServiceMapping == UaHttpServiceMapping.WebApi) != (requestDataTypeId != 0))
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "The HTTPS request type must match its fixed service mapping.");
        if (Options.WebApiServiceSet == UaWebApiServiceSet.Sessionless && !UaWebApiCatalog.IsSessionlessService(requestDataTypeId))
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "The WebApi service is outside the configured route set.");
        lock (_gate)
        {
            if (_stopping) throw new UaException(UaStatusCodes.BadConnectionClosed, "The HTTPS server transport is stopping.");
            if (_active >= Options.MaximumPendingRequests) throw new UaException(UaStatusCodes.BadServerTooBusy, "The HTTPS server request capacity has been reached.");
            _active++;
        }
        UaServerConnection? connection = null;
        IUaServiceRequest? request = null;
        try
        {
            using var deadline = new CancellationTokenSource(Options.OperationTimeout, _server.TimeProvider);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token, deadline.Token);
            var token = lifetime.Token;
            (IUaServiceRequest? Request, uint Handle, uint Status) decoded;
            try
            {
                if (requestBody is Stream stream)
                    decoded = await ReadRequestAsync(stream, contentLength, requestDataTypeId, token).ConfigureAwait(false);
                else
                {
                    token.ThrowIfCancellationRequested();
                    decoded = DecodeRequestBody((byte[])requestBody, requestDataTypeId);
                }
            }
            catch (UaException error)
            {
                if (Options.ServiceMapping == UaHttpServiceMapping.WebApi) throw;
                await WriteFaultAsync(0, error.StatusCode, writeResponse, token, jsonOptions).ConfigureAwait(false);
                return;
            }
            if (decoded.Request == null)
            {
                if (Options.ServiceMapping == UaHttpServiceMapping.WebApi)
                    throw new UaException(decoded.Status, "The WebApi body does not match the route request type.");
                await WriteFaultAsync(decoded.Handle, decoded.Status, writeResponse, token, jsonOptions).ConfigureAwait(false);
                return;
            }
            request = decoded.Request;
            token.ThrowIfCancellationRequested();
            if (request is OpenSecureChannelRequest or CloseSecureChannelRequest)
            {
                await WriteFaultAsync(request.RequestHeader.RequestHandle, UaStatusCodes.BadServiceUnsupported, writeResponse, token, jsonOptions).ConfigureAwait(false);
                return;
            }
            var selectedPolicy = Options.RequireClientCertificate ? _server.Security!.SecurityPolicyUri : UaSecurityPolicies.None;
            if ((string.IsNullOrEmpty(securityPolicyUri) ? UaSecurityPolicies.None : securityPolicyUri) != selectedPolicy
                && request is not (GetEndpointsRequest or FindServersRequest or FindServersOnNetworkRequest))
            {
                await WriteFaultAsync(request.RequestHeader.RequestHandle, UaStatusCodes.BadSecurityPolicyRejected, writeResponse, token, jsonOptions).ConfigureAwait(false);
                return;
            }
            connection = new UaServerConnection(_server, this, tlsClientCertificate, token, jsonOptions, requestContext);
            lock (_gate) _connections.Add(connection);
            await connection.ProcessServiceAsync(request, writeResponse).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        catch (OperationCanceledException error) when (_shutdown.IsCancellationRequested)
        { throw new UaException(UaStatusCodes.BadConnectionClosed, "The HTTPS server transport stopped before the response completed.", error); }
        catch (OperationCanceledException error)
        { throw new UaException(UaStatusCodes.BadRequestTimeout, "The HTTPS server operation exceeded its deadline.", error); }
        finally
        {
            try { if (connection != null) await connection.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                if (request is ActivateSessionRequest activate) activate.UserIdentityToken.Body?.AsSpan().Clear();
                lock (_gate)
                {
                    if (connection != null) _connections.Remove(connection);
                    _active--;
                    if (_active == 0) _drained?.TrySetResult();
                }
            }
        }
    }

    /// <summary>长度声明在租用前验证；未知长度只增长至上限，额外探测字节和异常前可能写入区均清零。</summary>
    private async ValueTask<(IUaServiceRequest? Request, uint Handle, uint Status)> ReadRequestAsync(Stream stream, long? declared,
        uint requestDataTypeId, CancellationToken token)
    {
        var maximum = Options.Limits.MaxMessageLength;
        if (declared < 0 || declared > maximum) throw new UaException(UaStatusCodes.BadRequestTooLarge, "The HTTPS request Content-Length exceeds the message budget.");
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, declared.HasValue ? (int)declared.Value : Math.Min(maximum, InitialBodyCapacity)));
        var used = 0;
        var clearLength = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (used == maximum)
                {
                    var extra = new byte[1];
                    try
                    {
                        if (await stream.ReadAsync(extra, token).ConfigureAwait(false) != 0)
                            throw new UaException(UaStatusCodes.BadRequestTooLarge, "The HTTPS request stream exceeds the message budget.");
                    }
                    finally { extra.AsSpan().Clear(); }
                    break;
                }
                if (used == buffer.Length)
                {
                    var next = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximum, (long)buffer.Length * 2));
                    buffer.AsSpan(0, used).CopyTo(next);
                    buffer.AsSpan(0, clearLength).Clear();
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = next;
                    clearLength = used;
                }
                var available = Math.Min(buffer.Length - used, maximum - used);
                clearLength = Math.Max(clearLength, used + available);
                var read = await stream.ReadAsync(buffer.AsMemory(used, available), token).ConfigureAwait(false);
                if (read == 0) break;
                used += read;
            }
            token.ThrowIfCancellationRequested();
            if (declared.HasValue && used != declared.Value) throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS request length does not match Content-Length.");
            return DecodeRequestBody(buffer.AsSpan(0, used), requestDataTypeId);
        }
        finally
        {
            buffer.AsSpan(0, clearLength).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>两种输入都验证实际字节数，解码失败时只回显已能完整识别的请求句柄。</summary>
    private (IUaServiceRequest? Request, uint Handle, uint Status) DecodeRequestBody(ReadOnlySpan<byte> body, uint requestDataTypeId)
    {
        if (body.Length > Options.Limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadRequestTooLarge, "The HTTPS request Content-Length exceeds the message budget.");
        try { return (DecodeRequest(body, requestDataTypeId), 0, UaStatusCodes.Good); }
        catch (UaException error) { return (null, ReadRequestHandle(body), error.StatusCode); }
    }

    /// <summary>完整解码一次实际请求；JSON只接受服务模型，缺省请求头按规范补空且不进入UASC。</summary>
    private IUaServiceRequest DecodeRequest(ReadOnlySpan<byte> body, uint requestDataTypeId)
    {
        if (Options.MessageEncoding == UaServiceMessageEncoding.Binary) return UaServerConnection.DecodeRequest(body, Options.Limits);
        var context = Options.JsonContext ?? _server.AddressSpace.TextEncodingContext;
        var decoded = Options.ServiceMapping == UaHttpServiceMapping.WebApi
            ? UaJsonEncoding.DecodeMessage(body, new UaNodeId(requestDataTypeId), context, Options.Limits)
            : UaJsonEncoding.DecodeMessage(body, context, Options.Limits);
        if (decoded is not IUaServiceRequest request)
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS JSON message is not a service request.");
        request.RequestHeader ??= new();
        return request;
    }

    /// <summary>仅在完整解码失败后读取公共请求头前缀；截断前缀不能猜测句柄，也不重复解析业务正文。</summary>
    private uint ReadRequestHandle(ReadOnlySpan<byte> body)
    {
        if (Options.MessageEncoding == UaServiceMessageEncoding.Json) return ReadJsonRequestHandle(body);
        try
        {
            var reader = new UaBinaryReader(body, Options.Limits);
            _ = reader.ReadNodeId();
            _ = reader.ReadNodeId();
            _ = reader.ReadDateTime();
            return reader.ReadUInt32();
        }
        catch (UaException) { return 0; }
    }

    /// <summary>仅错误路径扫描公共关联字段；重复头、重复句柄、无效JSON或尾随内容不能产生猜测身份。</summary>
    public uint ReadJsonRequestHandle(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new UaJsonReader(body, Options.JsonContext ?? _server.AddressSpace.TextEncodingContext, Options.Limits);
            reader.StartObject();
            uint handle = 0;
            ulong rootSeen = 0;
            while (reader.HasProperty)
            {
                if (!reader.PropertyEquals("RequestHeader"u8)) { reader.SkipProperty(); continue; }
                UaJsonReader.MarkField(ref rootSeen, 0);
                reader.ReadPropertyValue();
                if (reader.TryReadNull()) continue;
                reader.StartObject();
                ulong headerSeen = 0;
                while (reader.HasProperty)
                {
                    if (!reader.PropertyEquals("RequestHandle"u8)) { reader.SkipProperty(); continue; }
                    UaJsonReader.MarkField(ref headerSeen, 0);
                    reader.ReadPropertyValue();
                    handle = reader.ReadUInt32();
                }
                reader.EndObject();
            }
            reader.EndObject();
            reader.EnsureEnd();
            return handle;
        }
        catch (UaException) { return 0; }
    }

    /// <summary>服务及ServiceFault共用固定入口编码，地址空间目录换代在本次写入前原子捕获。</summary>
    public byte[] EncodeResponse(IUaServiceResponse response, UaEncodingLimits limits, UaJsonEncodingOptions? jsonOptions = null)
        => Options.MessageEncoding == UaServiceMessageEncoding.Json
            ? UaJsonEncoding.EncodeMessage(response, Options.JsonContext ?? _server.AddressSpace.TextEncodingContext, limits,
                Options.ServiceMapping == UaHttpServiceMapping.WebApi ? jsonOptions ?? UaWebApiCatalog.JsonOptions : null,
                Options.ServiceMapping == UaHttpServiceMapping.WebApi ? false : null)
            : UaMessageEncoding.EncodeMessage(response, limits);

    /// <summary>可读取公共头前缀时回显原句柄，连前缀也被截断的拒绝使用零句柄。</summary>
    private async ValueTask WriteFaultAsync(uint handle, uint status, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        CancellationToken token, UaJsonEncodingOptions? jsonOptions)
    {
        var body = EncodeResponse(new ServiceFault
        {
            ResponseHeader = new()
            { RequestHandle = handle, ServiceResult = status, Timestamp = _server.TimeProvider.GetUtcNow().UtcDateTime }
        }, Options.Limits, jsonOptions);
        try { await write(body, token).ConfigureAwait(false); token.ThrowIfCancellationRequested(); }
        finally { body.AsSpan().Clear(); }
    }

    /// <summary>跨HTTP请求取消同一逻辑Session的目标句柄，先固定上下文再调用业务取消，避免在传输锁内运行回调。</summary>
    internal uint CancelRequests(UaNodeId session, uint handle)
    {
        UaServerConnection[] connections;
        lock (_gate)
        {
            connections = new UaServerConnection[_connections.Count];
            _connections.CopyTo(connections);
        }
        uint count = 0;
        foreach (var connection in connections) count += connection.CancelRequests(session, handle);
        return count;
    }

    /// <summary>在验证任何上游身份前取得双层预算，超额不等待也不执行认证回调。</summary>
    internal void EnterSessionless(string peer)
    {
        lock (_gate)
        {
            if (_stopping) throw new UaException(UaStatusCodes.BadConnectionClosed, "The HTTPS server transport is stopping.");
            var options = Options.Sessionless!;
            _sessionlessPeers!.TryGetValue(peer, out var count);
            if (_sessionlessActive >= options.MaximumPendingRequests || count >= options.MaximumPendingRequestsPerPeer)
                throw new UaException(UaStatusCodes.BadServerTooBusy, "The sessionless request capacity has been reached.");
            _sessionlessPeers[peer] = count + 1;
            _sessionlessActive++;
        }
    }

    /// <summary>只归还已经准入的原请求，地址最后一个操作结束后删除索引，响应失败及取消同样执行。</summary>
    internal void ExitSessionless(string peer)
    {
        lock (_gate)
        {
            var count = _sessionlessPeers![peer];
            if (count == 1) _sessionlessPeers.Remove(peer);
            else _sessionlessPeers[peer] = count - 1;
            _sessionlessActive--;
        }
    }

    /// <summary>停止准入并发出异步取消，服务器可在释放订阅和模型之前先使全部HTTP业务退场。</summary>
    internal void Stop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active == 0) _drained.TrySetResult();
            _disposeTask = DisposeCoreAsync(_shutdown.CancelAsync(), _drained.Task);
        }
    }

    /// <summary>取消回调异常仍排空和退休会话，再释放本实例拥有的取消资源。</summary>
    private async Task DisposeCoreAsync(Task cancellation, Task drained)
    {
        try
        {
            await drained.ConfigureAwait(false);
            _server.RetireHttpsSessions(this);
            await cancellation.ConfigureAwait(false);
        }
        finally { _shutdown.Dispose(); }
    }

    /// <summary>重复释放共同等待真正排空；不释放服务器、TLS宿主或请求响应流。</summary>
    public ValueTask DisposeAsync()
    {
        Stop();
        lock (_gate) return new(_disposeTask!);
    }
}
