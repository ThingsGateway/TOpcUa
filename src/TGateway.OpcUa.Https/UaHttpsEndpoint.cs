using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;

using HttpStatusCode = System.Net.HttpStatusCode;
using MediaTypeHeaderValue = System.Net.Http.Headers.MediaTypeHeaderValue;

namespace TGateway.OpcUa.Https;

/// <summary>TouchSocket的固定Binary或JSON插件入口，实际TLS身份由所属连接提供，服务共用原UA运行时。</summary>
public sealed class UaHttpsEndpoint : PluginBase, IHttpPlugin
{
    /// <summary>由服务器初始化的逻辑监听入口，生命周期由服务器或显式宿主释放。</summary>
    private readonly UaHttpsServerTransport _transport;

    /// <summary>TouchSocket解析后的路径和查询按完整字符串匹配，不使用Host或拆分后的查询集合选取UA入口。</summary>
    private readonly string _requestTarget;

    /// <summary>显式文档入口只在构造时物化一次，异步发送借用稳定内存而不在每次请求重建UTF8。</summary>
    private readonly byte[]? _openApiDocument;

    /// <summary>仅可信宿主显式提供的身份验证，无会话准入和期限由核心入口统一包围此回调。</summary>
    private readonly UaHttpsIdentityProvider? _identityProvider;

    /// <summary>固定该插件拥有的业务入口，不接管服务器或TLS监听器所有权。</summary>
    public UaHttpsEndpoint(UaHttpsServerTransport transport, UaHttpsIdentityProvider? identityProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _identityProvider = identityProvider;
        _requestTarget = Uri.UnescapeDataString(transport.Endpoint.PathAndQuery);
        if (transport.ServiceMapping == UaHttpServiceMapping.WebApi) _requestTarget = _requestTarget.TrimEnd('/');
        if (transport.ExposesOpenApiDocument) _openApiDocument = transport.OpenApiDocument.ToArray();
    }

    /// <summary>验证真实TLS及HTTP元数据后借用请求流，未读完的正文通过关闭连接结束，不让框架继续排空。</summary>
    public async Task OnHttpRequest(IHttpSessionClient client, HttpContextEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(e);
        var request = e.Context.Request;
        var response = e.Context.Response;
        if (client is UaHttpsSessionClient { UseSsl: true } && _openApiDocument != null
            && request.URL == _requestTarget + "/openapi.json" && request.Method == TouchSocket.Http.HttpMethod.Get)
        {
            request.KeepAlive = false;
            response.Headers[HttpHeaders.Connection] = "close";
            response.SetStatus((int)HttpStatusCode.OK, "OK");
            response.ContentType = UaWebApiCatalog.ContentType;
            response.ContentLength = _openApiDocument.Length;
            await response.WriteAsync(_openApiDocument, client.ClosedToken).ConfigureAwait(false);
            return;
        }
        var status = client is UaHttpsSessionClient { UseSsl: true } ? ValidateRequest(request) : HttpStatusCode.BadRequest;
        if (status != HttpStatusCode.OK)
        {
            if (status == HttpStatusCode.MethodNotAllowed) response.Headers[HttpHeaders.Allow] = "POST";
            request.KeepAlive = false;
            response.Headers[HttpHeaders.Connection] = "close";
            response.SetStatus((int)status, status.ToString());
            response.ContentLength = 0;
            await response.AnswerAsync(client.ClosedToken).ConfigureAwait(false);
            return;
        }
        var session = (UaHttpsSessionClient)client;
        var requestType = _transport.ServiceMapping == UaHttpServiceMapping.WebApi
            && UaWebApiCatalog.TryGetRoute(request.URL[_requestTarget.Length..], out var route) ? route.RequestDataType : 0;
        var jsonOptions = requestType == 0 ? null : WebApiResponseOptions(request);
        using var body = new UaHttpRequestStream(request, session.RequestReader);
        var started = false;
        try
        {
            var policy = request.Headers.Get(UaHttpsServerTransport.SecurityPolicyHeader);
            await _transport.ProcessAsync(body, request.IsChunk ? null : request.ContentLength, policy.Count == 0 ? null : policy[0],
                async (bytes, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!body.Completed || request.IsChunk)
                    {
                        request.KeepAlive = false;
                        response.Headers[HttpHeaders.Connection] = "close";
                    }
                    response.SetStatus((int)HttpStatusCode.OK, "OK");
                    response.ContentType = requestType == 0 ? _transport.MediaType : _transport.MediaType
                        + (ReferenceEquals(jsonOptions, UaWebApiCatalog.VerboseOptions) ? "; encoding=verbose" : "; encoding=compact");
                    response.ContentLength = bytes.Length;
                    started = true;
                    await response.WriteAsync(bytes, token).ConfigureAwait(false);
                }, session.TlsClientCertificate, client.ClosedToken, requestType, jsonOptions,
                new(session.IP, _identityProvider == null ? null : token => _identityProvider(session, e.Context, token))
                { TlsServerCertificate = session.TlsServerCertificate }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (client.ClosedToken.IsCancellationRequested)
        { await session.AbortResponseAsync().ConfigureAwait(false); }
        catch (IOException) { await session.AbortResponseAsync().ConfigureAwait(false); }
        catch (UaException error)
        {
            if (started) { await session.AbortResponseAsync().ConfigureAwait(false); return; }
            status = error.StatusCode switch
            {
                UaStatusCodes.BadServerTooBusy or UaStatusCodes.BadConnectionClosed => HttpStatusCode.ServiceUnavailable,
                UaStatusCodes.BadRequestTimeout => HttpStatusCode.GatewayTimeout,
                UaStatusCodes.BadRequestTooLarge or UaStatusCodes.BadEncodingLimitsExceeded => HttpStatusCode.RequestEntityTooLarge,
                UaStatusCodes.BadDecodingError or UaStatusCodes.BadTypeMismatch or UaStatusCodes.BadDataEncodingUnsupported
                    when _transport.ServiceMapping == UaHttpServiceMapping.WebApi => HttpStatusCode.BadRequest,
                _ => HttpStatusCode.InternalServerError
            };
            request.KeepAlive = false;
            response.Headers[HttpHeaders.Connection] = "close";
            response.SetStatus((int)status, status.ToString());
            response.ContentLength = 0;
            await response.AnswerAsync(client.ClosedToken).ConfigureAwait(false);
        }
    }

    /// <summary>Accept优先选择响应编码，无偏好时沿用请求Content-Type；未知编码按Part6回到Compact，不修改共享选项。</summary>
    private static UaJsonEncodingOptions WebApiResponseOptions(HttpRequest request)
    {
        var content = request.ContentType;
        var fallback = content.Count == 1 ? ParseWebApiOptions(content[0], UaWebApiCatalog.JsonOptions) : UaWebApiCatalog.JsonOptions;
        var accept = request.Headers.Get(HttpHeaders.Accept);
        return accept.Count == 1 ? ParseWebApiOptions(accept[0], fallback) : fallback;
    }

    /// <summary>缺少编码偏好时沿用明确的回退值；出现未知编码时按规范回到Compact，不能影响共享选项。</summary>
    private static UaJsonEncodingOptions ParseWebApiOptions(string? value, UaJsonEncodingOptions fallback)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var header)
            || !string.Equals(header.MediaType, UaWebApiCatalog.ContentType, StringComparison.OrdinalIgnoreCase)) return fallback;
        foreach (var parameter in header.Parameters)
            if (string.Equals(parameter.Name, "encoding", StringComparison.OrdinalIgnoreCase))
                return string.Equals(parameter.Value?.Trim('"'), "verbose", StringComparison.OrdinalIgnoreCase)
                    ? UaWebApiCatalog.VerboseOptions : UaWebApiCatalog.JsonOptions;
        return fallback;
    }

    /// <summary>HTTP头部及目标的共同校验发生在正文读取前，重复策略、长度或冲突分帧均不能进入服务。</summary>
    internal HttpStatusCode ValidateRequest(HttpRequest request)
    {
        if (request.Method != TouchSocket.Http.HttpMethod.Post) return HttpStatusCode.MethodNotAllowed;
        if (_transport.ServiceMapping == UaHttpServiceMapping.WebApi)
        {
            if (!request.URL.StartsWith(_requestTarget + "/", StringComparison.Ordinal)
                || !UaWebApiCatalog.TryGetRoute(request.URL[_requestTarget.Length..], out var route)
                || _transport.WebApiServiceSet == UaWebApiServiceSet.Sessionless && !UaWebApiCatalog.IsSessionlessService(route.RequestDataType))
                return HttpStatusCode.NotFound;
        }
        else if (!string.Equals(request.URL, _requestTarget, StringComparison.Ordinal)) return HttpStatusCode.NotFound;
        var policies = 0;
        var lengths = 0;
        var encodings = 0;
        var mediaTypes = 0;
        foreach (var header in request.Headers)
        {
            if (string.Equals(header.Key, UaHttpsServerTransport.SecurityPolicyHeader, StringComparison.OrdinalIgnoreCase))
            {
                if (++policies > 1 || header.Value.Count != 1) return HttpStatusCode.BadRequest;
            }
            else if (string.Equals(header.Key, HttpHeaders.ContentLength, StringComparison.OrdinalIgnoreCase))
            {
                if (++lengths > 1 || header.Value.Count != 1 || !long.TryParse(header.Value[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var length) || length != request.ContentLength) return HttpStatusCode.BadRequest;
            }
            else if (string.Equals(header.Key, HttpHeaders.TransferEncoding, StringComparison.OrdinalIgnoreCase))
            {
                if (++encodings > 1 || header.Value.Count != 1 || !string.Equals(header.Value[0], "chunked", StringComparison.OrdinalIgnoreCase))
                    return HttpStatusCode.BadRequest;
            }
            else if (string.Equals(header.Key, HttpHeaders.ContentType, StringComparison.OrdinalIgnoreCase) && ++mediaTypes > 1)
                return HttpStatusCode.UnsupportedMediaType;
        }
        if (lengths != 0 && encodings != 0) return HttpStatusCode.BadRequest;
        var types = request.ContentType;
        if (types.Count != 1 || !MediaTypeHeaderValue.TryParse(types[0], out var media)
            || !string.Equals(media.MediaType, _transport.MediaType, StringComparison.OrdinalIgnoreCase))
            return HttpStatusCode.UnsupportedMediaType;
        return HttpStatusCode.OK;
    }
}
