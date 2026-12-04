using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过测试声明的服务响应控制网络完成时序，不读取或修改生产对象内部状态。
/// </summary>
internal sealed class UaTypeDiscoveryTransport : IUaServiceTransport
{
    /// <summary>
    /// 当前用例声明的服务处理规则与同步屏障。
    /// </summary>
    private readonly Func<IUaServiceRequest, CancellationToken, Task<IUaServiceResponse>> _handler;

    /// <summary>
    /// 固定本用例的响应提供者，不创建真实网络连接。
    /// </summary>
    internal UaTypeDiscoveryTransport(Func<IUaServiceRequest, CancellationToken, Task<IUaServiceResponse>> handler)
    {
        _handler = handler;
    }

    /// <summary>
    /// 保留请求的实际类型与取消令牌，错误响应类型会直接导致测试失败。
    /// </summary>
    public async ValueTask<T> InvokeAsync<T>(IUaServiceRequest request, UaResponseDecoder<T> decoder,
        CancellationToken cancellationToken = default) where T : IUaServiceResponse
    {
        var response = await _handler(request, cancellationToken);
        return response is T typed ? typed : throw new InvalidOperationException("Unexpected test service response type.");
    }
}
