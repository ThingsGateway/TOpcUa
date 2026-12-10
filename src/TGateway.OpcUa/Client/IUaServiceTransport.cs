using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 从当前位置读取一个服务响应，并推进二进制读取器。
/// </summary>
public delegate T UaResponseDecoder<T>(ref UaBinaryReader reader) where T : IUaServiceResponse;

/// <summary>
/// 所有标准服务共用的安全通道请求边界。
/// </summary>
public interface IUaServiceTransport
{
    /// <summary>
    /// 固定请求关联，等待对应响应并执行专用解码器。
    /// </summary>
    ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, CancellationToken cancellationToken = default) where T : IUaServiceResponse;

    /// <summary>
    /// 文本传输可用 <paramref name="responseConverter"/> 转换已解析的响应。默认实现使用 <paramref name="decoder"/> 读取二进制正文。
    /// </summary>
    ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(responseConverter);
        return InvokeAsync(request, decoder, cancellationToken);
    }
}
