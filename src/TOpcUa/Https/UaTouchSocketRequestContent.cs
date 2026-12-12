using System;
using System.Globalization;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Http;

namespace TOpcUa.Https;

/// <summary>直接借用 UA 编码内存写入原生管线，并在响应解析前验证原始头部。</summary>
internal sealed class UaTouchSocketRequestContent(ReadOnlyMemory<byte> body, string contentType, UaTouchSocketHttpConnection connection) : HttpContent
{
    /// <summary>长度按协议使用不受区域设置影响的十进制格式。</summary>
    private readonly string _length = body.Length.ToString(CultureInfo.InvariantCulture);

    /// <summary>正文走异步管线写入，避免头部构建期间复制完整UA消息。</summary>
    protected override bool OnBuildingContent<TByteBlock>(ref TByteBlock byteBlock) => false;

    /// <summary>直接声明准确字节长度和 UA 媒体类型。</summary>
    protected override void OnBuildingHeader(IHttpHeader header)
    {
        header.Add(HttpHeaders.ContentLength, _length);
        header.Add(HttpHeaders.ContentType, contentType);
    }

    /// <summary>写入完成后刷新并检查响应头，整个过程沿用请求的取消与期限。</summary>
    protected override async Task WriteContent(PipeWriter writer, CancellationToken cancellationToken)
    {
        await writer.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await connection.ValidateResponseHeaderAsync(cancellationToken).ConfigureAwait(false);
    }
}
