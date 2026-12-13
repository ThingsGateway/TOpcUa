using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>在真实HTTP和Binary边界记录会话身份并控制交错，最终服务仍经过正式ASP.NET适配。</summary>
internal sealed class HttpsSessionProbe(HttpsServerFixture fixture)
{
    /// <summary>仅记录测试解码副本，不修改传输持有的正文或调用方模型。</summary>
    internal ConcurrentQueue<IUaServiceRequest> Requests { get; } = new();

    /// <summary>通过正常HttpContent写入保留原正文视图，结束后核对敏感数据清零。</summary>
    internal ConcurrentQueue<ReadOnlyMemory<byte>> Bodies { get; } = new();

    /// <summary>处理请求前调用的异步回调，可在指定请求上暂停并观察取消。</summary>
    internal Func<IUaServiceRequest, CancellationToken, Task>? Before { get; set; }

    /// <summary>显式损坏指定线上响应以验证协议防御，未指定时原样返回真实服务结果。</summary>
    internal Func<IUaServiceRequest, IUaServiceResponse, IUaServiceResponse>? Rewrite { get; set; }

    /// <summary>捕获、解码和回写均保留真实请求句柄，避免错误关联掩盖被测会话行为。</summary>
    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
    {
        using var capture = new HttpsBinaryRequestCapture();
        await message.Content!.CopyToAsync(capture, token);
        Bodies.Enqueue(capture.Body);
        var request = Decode(capture.Body.Span);
        Requests.Enqueue(request);
        if (Before != null) await Before(request, token);
        var response = await fixture.SendAsync(message, token);
        if (Rewrite == null || response.StatusCode != HttpStatusCode.OK) return response;
        try
        {
            var decoded = HttpsServerFixture.Decode(await response.Content.ReadAsByteArrayAsync(token));
            var rewritten = Rewrite(request, decoded);
            if (ReferenceEquals(decoded, rewritten)) return response;
            response.Dispose();
            return new(HttpStatusCode.OK)
            {
                RequestMessage = message,
                Content = new ByteArrayContent(UaMessageEncoding.EncodeMessage(rewritten)) { Headers = { ContentType = new(UaHttpsServerTransport.ContentType) } }
            };
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>源生成目录识别请求并完整消费正文，不借反射执行服务。</summary>
    private static IUaServiceRequest Decode(ReadOnlySpan<byte> body)
    {
        var reader = new UaBinaryReader(body);
        var id = reader.ReadNodeId();
        if (id.NamespaceIndex != 0 || id.Kind != 0)
            throw new InvalidOperationException("The test received a nonstandard service encoding identity.");
        var request = UaProtocolCodec.Decode(id.NumericIdentifier, ref reader) as IUaServiceRequest
            ?? throw new InvalidOperationException("The test received an unknown service request.");
        reader.EnsureEnd();
        return request;
    }
}
