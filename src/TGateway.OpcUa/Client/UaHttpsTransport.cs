using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>Part6 HTTPS传输复用源生成Binary或Compact JSON服务；借用宿主HttpClient，不执行UASC握手或自动重放。</summary>
public sealed class UaHttpsTransport : IUaServiceTransport, IAsyncDisposable
{
    /// <summary>Part6可选安全策略内容头，JSON入口始终使用None而不广告UASC安全。</summary>
    private const string SecurityPolicyHeader = "OPCUA-SecurityPolicy";

    /// <summary>未知长度响应从小缓冲开始，增长始终受完整消息上限约束。</summary>
    private const int InitialResponseCapacity = 16 * 1024;

    /// <summary>端点按原始路径POST，不修改宿主提供的共享BaseAddress或默认头。</summary>
    private readonly Uri _endpoint;

    /// <summary>客户端及其TLS证书、连接池和重定向策略始终归宿主，不随本传输停止而释放。</summary>
    private readonly HttpClient? _client;

    /// <summary>原生 WSS 消息承载复用同一生成编解码与关联校验，返回独占响应字节而不构造虚假 HTTP 交换。</summary>
    private readonly Func<ReadOnlyMemory<byte>, RequestHeader, bool, CancellationToken, ValueTask<byte[]>>? _exchange;

    /// <summary>同一多路复用 WSS 的所有 Session 共享线句柄来源，防止管理与业务传输各自从零碰撞。</summary>
    private readonly Func<uint>? _nextHandle;

    /// <summary>安装前验证的不可变传输选项，不在请求期间借用可变配置。</summary>
    private readonly UaHttpsTransportOptions _options;

    /// <summary>在途准入、一次停止及排空信号共用短锁，编码和网络操作均在锁外。</summary>
    private readonly object _gate = new();

    /// <summary>只取消本实例的请求，不取消共享HttpClient上的其他业务。</summary>
    private readonly CancellationTokenSource _shutdown;

    /// <summary>每次准入占用一个名额，失败、取消和解码异常均在finally归还。</summary>
    private int _active;

    /// <summary>独占请求句柄跨并发调用递增，零值保留而不发给远端。</summary>
    private int _requestCounter;

    /// <summary>停止后拒绝后继请求，原已准入请求由实例取消令牌排空。</summary>
    private bool _stopped;

    /// <summary>仅在停止时存在在途请求才分配等待信号，普通调用不创建排空任务。</summary>
    private TaskCompletionSource? _drained;

    /// <summary>重复异步释放共享同一个完成结果，包括取消回调的真实失败。</summary>
    private TaskCompletionSource? _stopCompletion;

    /// <summary>只接受HTTPS绝对端点；宿主负责可信TLS、客户端证书和禁用不需要的自动重定向。</summary>
    public UaHttpsTransport(Uri endpoint, HttpClient client, UaHttpsTransportOptions? options = null)
        : this(endpoint, options, webSocket: false)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <summary>内部消息承载仅允许 WSS None/JSON 信封，网络生命周期继续由真实 TouchSocket 拥有。</summary>
    internal UaHttpsTransport(Uri endpoint, Func<ReadOnlyMemory<byte>, RequestHeader, bool, CancellationToken, ValueTask<byte[]>> exchange,
        Func<uint> nextHandle, UaHttpsTransportOptions options)
        : this(endpoint, options, webSocket: true)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(nextHandle);
        _exchange = exchange; _nextHandle = nextHandle;
    }

    /// <summary>两种真实承载共享固定消息预算，WSS 不能误入 HTTP 路由或 UA 应用加密映射。</summary>
    private UaHttpsTransport(Uri endpoint, UaHttpsTransportOptions? options, bool webSocket)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || (webSocket ? endpoint.Scheme is not ("wss" or "opc.wss") : endpoint.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("The absolute endpoint does not match its TLS message transport.", nameof(endpoint));
        options ??= new();
        if (webSocket && (options.MessageEncoding != UaServiceMessageEncoding.Json || options.ServiceMapping != UaHttpServiceMapping.Message
            || options.SecurityPolicyUri != UaSecurityPolicies.None))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "WSS JSON requires a None/JSON message envelope.");
        if (options.OperationTimeout <= TimeSpan.Zero || options.OperationTimeout > TimeSpan.FromDays(1)
            || options.MaximumPendingRequests is < 1 or > 1_000_000 || options.Limits == null || options.TimeProvider == null)
            throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS request budgets are invalid.");
        if (options.MessageEncoding is not (UaServiceMessageEncoding.Binary or UaServiceMessageEncoding.Json))
            throw new ArgumentOutOfRangeException(nameof(options), "The HTTPS message encoding is invalid.");
        if (options.MessageEncoding == UaServiceMessageEncoding.Json && (options.JsonContext == null || options.SecurityPolicyUri != UaSecurityPolicies.None))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "HTTPS JSON requires a fixed text encoding context and SecurityPolicy None.");
        if (options.ServiceMapping is not (UaHttpServiceMapping.Message or UaHttpServiceMapping.WebApi)
            || options.ServiceMapping == UaHttpServiceMapping.WebApi && (options.MessageEncoding != UaServiceMessageEncoding.Json || endpoint.Query.Length != 0))
            throw new ArgumentException("WebApi requires JSON and an HTTPS service root without a query.", nameof(options));
        if (options.SecurityPolicyUri != UaSecurityPolicies.None) _ = UaSecurityPolicy.Resolve(options.SecurityPolicyUri);
        _endpoint = endpoint;
        _options = options;
        _shutdown = new();
    }

    /// <summary>生成独占认证/关联头后仅提交一次POST，验证完整响应后才归还模型；调用方请求对象保持原值。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default)
        where T : IUaServiceResponse => InvokeCoreAsync(request, decoder, null, null, cancellationToken);

    /// <summary>源生成服务在JSON中直接转换已验证的完整模型，Binary继续使用原正文解码器。</summary>
    public ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(responseConverter);
        return InvokeCoreAsync(request, decoder, responseConverter, null, cancellationToken);
    }

    /// <summary>托管客户端显式指定认证代次；空NodeId也覆盖调用方头，防止发现请求借用外部身份。</summary>
    internal ValueTask<T> InvokeAuthenticatedAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        UaNodeId authenticationToken, CancellationToken cancellationToken, Func<IUaServiceResponse, T>? responseConverter = null) where T : IUaServiceResponse
        => InvokeCoreAsync(request, decoder, responseConverter, authenticationToken, cancellationToken);

    /// <summary>固定传输和托管认证共用一次编码、期限及HTTP交换，不改写原请求模型。</summary>
    private async ValueTask<T> InvokeCoreAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        Func<IUaServiceResponse, T>? responseConverter, UaNodeId? authenticationToken, CancellationToken cancellationToken)
        where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decoder);
        cancellationToken.ThrowIfCancellationRequested();
        if (request is OpenSecureChannelRequest or CloseSecureChannelRequest)
            throw new UaException(UaStatusCodes.BadServiceUnsupported, "HTTPS uses TLS instead of UASC channel services.");
        _ = UaServiceCatalog.ResponseEncodingId(request.BinaryEncodingId);
        var target = _options.ServiceMapping == UaHttpServiceMapping.WebApi
            ? new Uri(_endpoint.AbsoluteUri.TrimEnd('/') + UaWebApiCatalog.GetRoute(request.BinaryEncodingId).Path) : _endpoint;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_active >= _options.MaximumPendingRequests)
                throw new UaException(UaStatusCodes.BadTooManyOperations, "The HTTPS pending request capacity has been reached.");
            _active++;
        }
        try
        {
            var supplied = request.RequestHeader;
            var timeout = _options.OperationTimeout;
            if (supplied is { TimeoutHint: > 0 } && supplied.TimeoutHint < timeout.TotalMilliseconds)
                timeout = TimeSpan.FromMilliseconds(supplied.TimeoutHint);
            using var deadline = new CancellationTokenSource(timeout, _options.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _shutdown.Token);
            uint handle;
            do { handle = _nextHandle?.Invoke() ?? unchecked((uint)Interlocked.Increment(ref _requestCounter)); } while (handle == 0);
            var header = new RequestHeader {
                AuthenticationToken = authenticationToken ?? (_options.AuthenticationToken.IsNull ? supplied?.AuthenticationToken ?? default : _options.AuthenticationToken),
                RequestHandle = handle, Timestamp = _options.TimeProvider.GetUtcNow().UtcDateTime,
                TimeoutHint = (uint)Math.Ceiling(timeout.TotalMilliseconds), ReturnDiagnostics = supplied?.ReturnDiagnostics ?? 0,
                AuditEntryId = supplied?.AuditEntryId, AdditionalHeader = supplied?.AdditionalHeader ?? default };
            byte[]? body = null;
            try
            {
                try
                {
                    body = _options.MessageEncoding == UaServiceMessageEncoding.Json
                        ? UaJsonEncoding.EncodeRequest(request, header, _options.JsonContext, _options.Limits,
                            _options.ServiceMapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.JsonOptions : null,
                            _options.ServiceMapping != UaHttpServiceMapping.WebApi)
                        : UaMessageEncoding.EncodeRequest(request, header, _options.Limits);
                }
                catch (UaException error) when (error.StatusCode == UaStatusCodes.BadEncodingLimitsExceeded)
                { throw new UaException(UaStatusCodes.BadRequestTooLarge, "The HTTPS request exceeds its encoding budget.", error); }
                if (_exchange != null)
                {
                    var cancelable = request is not (CancelRequest or CreateSessionRequest or ActivateSessionRequest or CloseSessionRequest);
                    var bytes = await _exchange(body, header, cancelable, linked.Token).ConfigureAwait(false);
                    try
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (bytes.Length > _options.Limits.MaxMessageLength)
                            throw new UaException(UaStatusCodes.BadResponseTooLarge, "The WSS response exceeds its message budget.");
                        return DecodeJsonResponse(bytes, request.BinaryEncodingId, handle, decoder, responseConverter);
                    }
                    finally { bytes.AsSpan().Clear(); }
                }
                using var message = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(body) };
                var mediaType = _options.ServiceMapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ContentType
                    : _options.MessageEncoding == UaServiceMessageEncoding.Json ? UaHttpsServerTransport.JsonContentType : UaHttpsServerTransport.ContentType;
                message.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
                if (_options.SecurityPolicyUri != UaSecurityPolicies.None) message.Content.Headers.Add(SecurityPolicyHeader, _options.SecurityPolicyUri);
                using var response = await _client!.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (response.RequestMessage?.RequestUri is { } effective && effective != target)
                    throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The HTTPS response belongs to a redirected endpoint.");
                RequireHttpSuccess(response.StatusCode);
                if (!string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
                    throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS response has an unexpected media type.");
                return await ReadResponseAsync(response.Content, request.BinaryEncodingId, handle, decoder, responseConverter, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
            { throw new OperationCanceledException("The HTTPS service request was canceled by its caller.", error, cancellationToken); }
            catch (OperationCanceledException error) when (_shutdown.IsCancellationRequested)
            { throw new UaException(UaStatusCodes.BadConnectionClosed, "The HTTPS transport closed before the response completed.", error); }
            catch (OperationCanceledException error)
            { throw new UaException(UaStatusCodes.BadRequestTimeout, "The HTTPS request exceeded its deadline.", error); }
            catch (HttpRequestException error)
            {
                var status = error.HttpRequestError == HttpRequestError.SecureConnectionError ? UaStatusCodes.BadSecurityChecksFailed : UaStatusCodes.BadCommunicationError;
                throw new UaException(status, "The HTTPS service request failed.", error);
            }
            catch (IOException error)
            { throw new UaException(UaStatusCodes.BadCommunicationError, "The HTTPS response stream failed.", error); }
            finally { body?.AsSpan().Clear(); }
        }
        finally
        {
            lock (_gate)
            {
                _active--;
                if (_active == 0) _drained?.TrySetResult();
            }
        }
    }

    /// <summary>有长度响应先检查再租用缓冲；流式响应每次读取均有界，超限额外字节不进入增长缓冲。</summary>
    private async ValueTask<T> ReadResponseAsync<T>(HttpContent content, uint requestEncoding, uint handle, UaResponseDecoder<T> decoder,
        Func<IUaServiceResponse, T>? responseConverter, CancellationToken token)
        where T : IUaServiceResponse
    {
        var maximum = _options.Limits.MaxMessageLength;
        var declared = content.Headers.ContentLength;
        if (declared > maximum) throw new UaException(UaStatusCodes.BadResponseTooLarge, "The HTTPS Content-Length exceeds the response budget.");
        var capacity = Math.Max(1, declared.HasValue ? (int)declared.Value : Math.Min(InitialResponseCapacity, maximum));
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        var used = 0;
        var clearLength = 0;
        try
        {
            using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            while (true)
            {
                if (used == maximum)
                {
                    var excess = new byte[1];
                    try
                    {
                        if (await stream.ReadAsync(excess, token).ConfigureAwait(false) != 0)
                            throw new UaException(UaStatusCodes.BadResponseTooLarge, "The HTTPS response stream exceeds the response budget.");
                    }
                    finally { excess.AsSpan().Clear(); }
                    break;
                }
                if (used == buffer.Length)
                {
                    var next = ArrayPool<byte>.Shared.Rent((int)Math.Min(maximum, (long)buffer.Length * 2));
                    buffer.AsSpan(0, used).CopyTo(next);
                    ReturnBuffer(buffer, clearLength);
                    buffer = next;
                    clearLength = used;
                }
                var available = Math.Min(buffer.Length - used, maximum - used);
                clearLength = used + available;
                var read = await stream.ReadAsync(buffer.AsMemory(used, available), token).ConfigureAwait(false);
                if (read == 0) break;
                used += read;
            }
            token.ThrowIfCancellationRequested();
            if (declared.HasValue && used != declared.Value)
                throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS response does not match its Content-Length.");
            var result = _options.MessageEncoding == UaServiceMessageEncoding.Json
                ? DecodeJsonResponse(buffer.AsSpan(0, used), requestEncoding, handle, decoder, responseConverter)
                : DecodeResponse(buffer.AsSpan(0, used), requestEncoding, handle, decoder);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { ReturnBuffer(buffer, clearLength); }
    }

    /// <summary>解码器只同步借用池缓冲；源生成响应模型拥有全部数组，检查类型、关联、ServiceFault及尾随字节。</summary>
    private T DecodeResponse<T>(ReadOnlySpan<byte> body, uint requestEncoding, uint handle, UaResponseDecoder<T> decoder) where T : IUaServiceResponse
    {
        var reader = new UaBinaryReader(body, _options.Limits);
        var id = reader.ReadNodeId();
        if (id.Kind != 0 || id.NamespaceIndex != 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS response encoding identifier is invalid.");
        if (id.NumericIdentifier == UaNodeIdValues.ServiceFaultEncodingDefaultBinary)
        {
            var fault = UaProtocolCodec.ReadServiceFault(ref reader);
            reader.EnsureEnd();
            if (fault.ResponseHeader == null || fault.ResponseHeader.RequestHandle != handle || (fault.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) == 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS ServiceFault has an invalid request handle or severity.");
            throw new UaException(fault.ResponseHeader.ServiceResult, "The HTTPS peer returned a UA ServiceFault.") { IsServiceResponse = true };
        }
        if (id.NumericIdentifier != UaServiceCatalog.ResponseEncodingId(requestEncoding))
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS response type does not match its request.");
        var source = reader;
        var result = decoder(ref reader);
        reader.EnsureEnd();
        return ValidateResponse(result, handle, result?.ResponseHeader != null
            && ((result.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) == 0
                || UaMessageEncoding.MatchesServiceError(ref source, id.NumericIdentifier,
                    handle, result.ResponseHeader.ServiceResult)));
    }

    /// <summary>按现代数据类型信封验证真实响应，普通服务直接使用模型；显式Binary委托仍消费准确正文且缓冲清零。</summary>
    private T DecodeJsonResponse<T>(ReadOnlySpan<byte> body, uint requestEncoding, uint handle, UaResponseDecoder<T> decoder,
        Func<IUaServiceResponse, T>? responseConverter) where T : IUaServiceResponse
    {
        var decoded = _options.ServiceMapping == UaHttpServiceMapping.WebApi
            ? UaJsonEncoding.DecodeMessage(body, new UaNodeId(UaWebApiCatalog.GetRoute(requestEncoding).ResponseDataType), _options.JsonContext, _options.Limits)
            : UaJsonEncoding.DecodeMessage(body, _options.JsonContext, _options.Limits);
        if (decoded is not IUaServiceResponse response)
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS JSON message is not a service response.");
        if (response is ServiceFault fault)
        {
            if (fault.ResponseHeader == null || fault.ResponseHeader.RequestHandle != handle || (fault.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) == 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS JSON ServiceFault has an invalid request handle or severity.");
            throw new UaException(fault.ResponseHeader.ServiceResult, "The HTTPS peer returned a UA ServiceFault.") { IsServiceResponse = true };
        }
        if (response.BinaryEncodingId != UaServiceCatalog.ResponseEncodingId(requestEncoding))
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS JSON response type does not match its request.");
        ValidateResponse(response, handle);
        if (responseConverter != null) return ValidateResponse(responseConverter(response), handle, false);
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            var writer = new UaBinaryWriter(buffer, _options.Limits);
            response.Encode(ref writer);
            var reader = new UaBinaryReader(buffer.WrittenSpan, _options.Limits);
            var result = decoder(ref reader);
            reader.EnsureEnd();
            return ValidateResponse(result, handle, false);
        }
        finally { buffer.Clear(); }
    }

    /// <summary>解码或自定义转换都不能绕过准确关联与服务错误检查，模型必须拥有完整有效响应头。</summary>
    private static T ValidateResponse<T>(T result, uint handle, bool serviceResponse = true) where T : IUaServiceResponse
    {
        if (result?.ResponseHeader == null || result.ResponseHeader.RequestHandle != handle)
            throw new UaException(UaStatusCodes.BadDecodingError, "The HTTPS response handle does not match its request.");
        if ((result.ResponseHeader.ServiceResult & UaStatusCodeMasks.BadSeverity) != 0)
            throw new UaException(result.ResponseHeader.ServiceResult, "The HTTPS UA service failed.") { IsServiceResponse = serviceResponse };
        return result;
    }

    /// <summary>HTTP限流、认证、请求大小和网关超时保留不同UA状态，错误响应不作为二进制服务解码。</summary>
    private static void RequireHttpSuccess(HttpStatusCode status)
    {
        if ((int)status is >= 200 and < 300) return;
        var code = status switch {
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => UaStatusCodes.BadServerTooBusy,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => UaStatusCodes.BadUserAccessDenied,
            HttpStatusCode.RequestEntityTooLarge => UaStatusCodes.BadRequestTooLarge,
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => UaStatusCodes.BadRequestTimeout,
            _ => UaStatusCodes.BadUnknownResponse };
        throw new UaException(code, "The HTTPS endpoint rejected the HTTP service request.");
    }

    /// <summary>清理本次读取可能写入的区域后归还池数组，包含流在异常前写入但未报告的字节。</summary>
    private static void ReturnBuffer(byte[] buffer, int used)
    {
        buffer.AsSpan(0, used).Clear();
        ArrayPool<byte>.Shared.Return(buffer);
    }

    /// <summary>停止准入并取消本实例的在途请求，全部finally退出后完成；不释放共享HttpClient。</summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task drain;
        lock (_gate)
        {
            if (_stopCompletion != null) return new(_stopCompletion.Task);
            _stopped = true;
            completion = _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            drain = _active == 0 ? Task.CompletedTask : (_drained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        _ = CompleteStopAsync(completion, drain);
        return new(completion.Task);
    }

    /// <summary>取消回调失败也必须等已准入操作退场；清理异常通过所有重复DisposeAsync共享的任务报告。</summary>
    private async Task CompleteStopAsync(TaskCompletionSource completion, Task drain)
    {
        Exception? failure = null;
        try { await _shutdown.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        await drain.ConfigureAwait(false);
        _shutdown.Dispose();
        if (failure == null) completion.TrySetResult();
        else completion.TrySetException(failure);
    }
}
