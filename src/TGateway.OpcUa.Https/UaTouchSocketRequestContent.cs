using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;
using TouchSocket.Http;

namespace TGateway.OpcUa.Https;

/// <summary>直接借用上层已编码正文写入TouchSocket管线，不再物化第二份完整请求或接管内容所有权。</summary>
internal sealed class UaTouchSocketRequestContent : HttpContent
{
    /// <summary>调用方的消息在发送完成前持有内容，当前包装仅同步或异步借用。</summary>
    private readonly System.Net.Http.HttpContent _content;

    /// <summary>同一连接在发送完成后执行有界响应头预检，不允许依赖解析器覆盖重复分帧字段。</summary>
    private readonly UaTouchSocketHttpConnection _connection;

    /// <summary>绑定一次请求的正式内容，不提前读取或缓存正文。</summary>
    internal UaTouchSocketRequestContent(System.Net.Http.HttpContent content, UaTouchSocketHttpConnection connection)
    { _content = content; _connection = connection; }

    /// <summary>正文走异步管线写入，避免头部构建期间复制完整UA消息。</summary>
    protected override bool OnBuildingContent<TByteBlock>(ref TByteBlock byteBlock) => false;

    /// <summary>调用方已经复制并验证内容头，不重复添加长度或媒体类型。</summary>
    protected override void OnBuildingHeader(IHttpHeader header) { }

    /// <summary>仅释放流包装，原始HTTP内容和TouchSocket发送管线各由自己的所有者释放。</summary>
    protected override async Task WriteContent(PipeWriter writer, CancellationToken cancellationToken)
    {
        await using var stream = writer.AsStream(leaveOpen: true);
        await _content.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        await _connection.ValidateResponseHeaderAsync(cancellationToken).ConfigureAwait(false);
    }
}
