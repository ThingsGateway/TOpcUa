using System;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;

namespace TOpcUa.Tests;

/// <summary>测试专用 HTTP 消息对照适配，将既有报文断言送入正式原生连接池。</summary>
internal sealed class HttpsPoolMessageHandler(UaHttpsConnectionPool pool) : HttpMessageHandler
{
    /// <summary>只转换测试报文，网络、TLS、分帧与连接租约均由正式池处理。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post || request.Content == null)
            throw new HttpRequestException("The test UA request requires POST content.");
        if (request.Version.Major > 1 && request.VersionPolicy == HttpVersionPolicy.RequestVersionExact)
            throw new HttpRequestException("The test UA endpoint uses HTTP/1.1.");
        var contentType = request.Content.Headers.ContentType?.ToString() ?? UaHttpsServerTransport.ContentType;
        string? policy = null;
        if (request.Content.Headers.TryGetValues(UaHttpsServerTransport.SecurityPolicyHeader, out var values)) policy = string.Join(", ", values);
        try
        {
            var result = await pool.SendAsync(request.RequestUri!, await request.Content.ReadAsByteArrayAsync(cancellationToken), contentType, policy, cancellationToken);
            var response = new HttpResponseMessage((System.Net.HttpStatusCode)result.Response.StatusCode)
            { RequestMessage = request, Version = Version.Parse(result.Response.ProtocolVersion), Content = new StreamContent(result.Body) };
            foreach (var header in result.Response.Headers)
                foreach (var value in header.Value)
                    if (!response.Headers.TryAddWithoutValidation(header.Key, value)) response.Content.Headers.TryAddWithoutValidation(header.Key, value);
            return response;
        }
        catch (AuthenticationException error) { throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The native peer rejected TLS.", error); }
        catch (Exception error) when (error is System.IO.IOException or ArgumentException)
        { throw new HttpRequestException(HttpRequestError.ConnectionError, "The native peer rejected the exchange.", error); }
    }

    /// <summary>处理器只拥有传入的测试池，不影响其他测试资源。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) pool.Dispose();
        base.Dispose(disposing);
    }
}
