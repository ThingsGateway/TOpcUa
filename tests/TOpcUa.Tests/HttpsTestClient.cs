using System;
using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Https;

namespace TOpcUa.Tests;

/// <summary>测试边界将可控 HTTP 对端接入原生池合同，保留错误正文和独立微软对端的行为断言。</summary>
internal sealed class HttpsTestClient : UaHttpsConnectionPool
{
    /// <summary>只在测试中拥有的对端，可为确定性处理器或原生网络池。</summary>
    private readonly System.Net.Http.HttpClient _client;

    /// <summary>借用测试处理器产生响应，正式协议编码与解码仍由产品执行。</summary>
    internal HttpsTestClient(HttpMessageHandler handler) : base(new Uri("https://fixture.invalid/"))
        => _client = new(handler);

    /// <summary>以相同 HTTP 断言检查原生池的真实 TLS 与响应租约。</summary>
    internal HttpsTestClient(UaHttpsConnectionPool pool) : this(new HttpsPoolMessageHandler(pool)) { }

    /// <summary>对端请求的全局期限，协议自己的期限仍由调用方令牌控制。</summary>
    internal TimeSpan Timeout { get => _client.Timeout; set => _client.Timeout = value; }

    /// <summary>保留对端默认地址，验证产品不会修改宿主配置。</summary>
    internal Uri? BaseAddress { get => _client.BaseAddress; set => _client.BaseAddress = value; }

    /// <summary>共享对端头仅供测试宿主配置，与各请求认证头分开。</summary>
    internal System.Net.Http.Headers.HttpRequestHeaders DefaultRequestHeaders => _client.DefaultRequestHeaders;

    /// <summary>把产品提交的原始字节交给可控对端，返回同一流及原生响应元数据。</summary>
    public override async ValueTask<(TouchSocket.Http.HttpResponse Response, Stream Body)> SendAsync(Uri target,
        ReadOnlyMemory<byte> body, string contentType, string? securityPolicy = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ReadOnlyMemoryContent(body) };
        request.Content.Headers.ContentType = new(contentType);
        request.Headers.Accept.Add(new(contentType));
        if (securityPolicy != null) request.Content.Headers.Add(UaHttpsServerTransport.SecurityPolicyHeader, securityPolicy);
        HttpResponseMessage response;
        try { response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        { throw new AuthenticationException("The test peer rejected TLS.", error); }
        catch (HttpRequestException error) { throw new IOException("The test HTTP exchange failed.", error); }
        try
        {
            if (response.RequestMessage?.RequestUri is { } effective && effective != target)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The test peer redirected the request.");
            var native = new HttpsTestResponse(response);
            foreach (var header in response.Headers) foreach (var value in header.Value) native.Headers.Add(header.Key, value);
            foreach (var header in response.Content.Headers) foreach (var value in header.Value) native.Headers.Add(header.Key, value);
            if (response.Content.Headers.ContentLength is { } length) native.ContentLength = length;
            return (native, new HttpsTestResponseStream(response, await response.Content.ReadAsStreamAsync(cancellationToken)));
        }
        catch { response.Dispose(); throw; }
    }

    /// <summary>原始报文测试使用微软消息模型读取同一原生池的结果。</summary>
    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken token)
        => _client.SendAsync(request, completion, token);

    /// <summary>普通原始报文测试等待完整正文。</summary>
    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token = default)
        => _client.SendAsync(request, token);

    /// <summary>独立发现探针用于验证池未被协议实例释放。</summary>
    internal Task<HttpResponseMessage> GetAsync(string uri, CancellationToken token = default) => _client.GetAsync(uri, token);

    /// <summary>绝对地址探针使用相同对端，检验协议传输释放后宿主客户端仍可使用。</summary>
    internal Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token = default) => _client.GetAsync(uri, token);

    /// <summary>独立 HTTP 上传保留流式内容，验证服务端分块与声明长度行为。</summary>
    internal Task<HttpResponseMessage> PostAsync(Uri uri, HttpContent content, CancellationToken token = default)
        => _client.PostAsync(uri, content, token);

    /// <summary>先释放测试对端，再释放本替身的基础资源。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _client.Dispose();
        base.Dispose(disposing);
    }
}
