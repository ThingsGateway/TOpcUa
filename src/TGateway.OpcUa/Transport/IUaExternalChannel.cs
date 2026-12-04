using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>外部字节承载的立即关闭边界，接收回调只结束真实传输，不等待包含自身的接收任务。</summary>
internal interface IUaExternalChannel
{
    /// <summary>直接借用本次完整 UACP 分块直到真实发送结束，避免为外部承载重复构包。</summary>
    ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>最终ERR已写入后排空真实传输，随后立即关闭不能丢失协议拒绝正文。</summary>
    ValueTask CompleteSendAsync(CancellationToken cancellationToken);

    /// <summary>取消真实网络读写；完整接收和业务排空仍由各自拥有者等待。</summary>
    ValueTask CloseTransportAsync(string reason);
}
