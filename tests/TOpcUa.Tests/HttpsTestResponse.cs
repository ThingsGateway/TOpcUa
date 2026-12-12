using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.Tests;

/// <summary>将可控对端响应的状态和内容暴露为原生响应，正文所有权仍由测试响应流负责。</summary>
internal sealed class HttpsTestResponse : TouchSocket.Http.HttpResponse
{
    /// <summary>与正文流共同借用的对端响应，不能单独提前释放。</summary>
    private readonly HttpResponseMessage _response;

    /// <summary>复制仅由测试对端提供的状态信息，原始头由夹具逐值传递。</summary>
    internal HttpsTestResponse(HttpResponseMessage response)
    {
        _response = response;
        StatusCode = (int)response.StatusCode;
        ProtocolVersion = response.Version.ToString();
    }

    /// <summary>此对象表示客户端收到的响应。</summary>
    public override bool IsServer => false;

    /// <summary>需要完整内容的测试通过同一对端内容读取。</summary>
    public override async ValueTask<ReadOnlyMemory<byte>> GetContentAsync(CancellationToken cancellationToken = default)
        => await _response.Content.ReadAsByteArrayAsync(cancellationToken);

    /// <summary>需要流式内容的测试保留原流的取消和异常行为。</summary>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => await (await _response.Content.ReadAsStreamAsync(cancellationToken)).ReadAsync(buffer, cancellationToken);
}
