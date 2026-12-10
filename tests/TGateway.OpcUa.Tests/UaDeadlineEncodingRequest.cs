using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>在编码 GetEndpoints 正文时等待释放信号，用于验证发送期限包含同步编码耗时。</summary>
internal sealed class UaDeadlineEncodingRequest : IUaServiceRequest
{
    /// <summary>允许原服务头由客户端按当前调用覆盖，不修改调用者持有的头。</summary>
    public RequestHeader RequestHeader { get; set; } = new();

    /// <summary>对端采用标准发现请求解码，结果可以由独立TCP读回验证。</summary>
    public uint BinaryEncodingId => UaBinaryEncodingIds.GetEndpointsRequest;

    /// <summary>进入公开同步编码方法后发布阶段，业务调用不得提前返回。</summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>测试决定编码可结束的时点，不以固定睡眠推定进入阶段。</summary>
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>失败用例最终也能解除自己的同步编码等待。</summary>
    private readonly CancellationToken _timeout;

    /// <summary>仅约束测试拥有的同步扩展调用寿命。</summary>
    internal UaDeadlineEncodingRequest(CancellationToken timeout) => _timeout = timeout;

    /// <summary>无覆盖头编码同样遵守本次公开实现。</summary>
    public void Encode(ref UaBinaryWriter writer) => Encode(ref writer, RequestHeader);

    /// <summary>发出编码已开始的信号，等待放行后用本次调用的请求头写入完整正文。</summary>
    public void Encode(ref UaBinaryWriter writer, RequestHeader requestHeader)
    {
        Entered.TrySetResult();
        Release.Task.WaitAsync(_timeout).GetAwaiter().GetResult();
        UaProtocolCodec.WriteGetEndpointsRequest(ref writer, new GetEndpointsRequest { EndpointUrl = "expired-during-encoding" }, requestHeader);
    }
}
