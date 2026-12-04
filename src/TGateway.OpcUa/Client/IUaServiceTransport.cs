using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 编译期绑定的响应解码委托，不通过反射构造响应模型。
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
    /// 源生成服务同时提供Binary正文解码和完整模型转换，文本传输可直接返回模型；既有传输继续执行原解码委托。
    /// </summary>
    ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder, Func<IUaServiceResponse, T> responseConverter,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        ArgumentNullException.ThrowIfNull(responseConverter);
        return InvokeAsync(request, decoder, cancellationToken);
    }
}
