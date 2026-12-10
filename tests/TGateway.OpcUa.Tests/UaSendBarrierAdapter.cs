using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 在选定的 UA 消息分块写入前暂停发送，供调用方安排取消或排队请求。
/// </summary>
internal sealed class UaSendBarrierAdapter : DeviceSingleStreamDataHandleAdapter<UaTcpMessage>
{
    /// <summary>
    /// 原始固定头提供帧长，接收正文前必须先完整取得。
    /// </summary>
    private const int TcpHeaderLength = 8;

    /// <summary>
    /// 适配器在握手后安装，目标从第一块服务消息开始计数。
    /// </summary>
    private readonly int _target;

    /// <summary>
    /// 仅作为排队屏障时，释放后继续真实传输。
    /// </summary>
    private readonly bool _fail;

    /// <summary>
    /// 需要保留给调用方的原始操作取消令牌。
    /// </summary>
    private readonly CancellationToken _operation;

    /// <summary>
    /// 测试失效时也能解除构包回调等待。
    /// </summary>
    private readonly CancellationToken _deadline;

    /// <summary>
    /// 进入消息构包路径的块数，排队请求不应越过故障点。
    /// </summary>
    private int _observed;

    /// <summary>
    /// 只有进入指定真实构包回调才发布屏障。
    /// </summary>
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 调用方安排取消及排队请求后解除屏障。
    /// </summary>
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 已进入发送回调的分块数，包含当前暂停的分块。
    /// </summary>
    internal int ObservedChunks => Volatile.Read(ref _observed);

    /// <summary>
    /// 固定目标与测试预算，测试接收只允许小型完整帧。
    /// </summary>
    internal UaSendBarrierAdapter(int target, bool fail, CancellationToken operation, CancellationToken deadline)
    {
        _target = target;
        _fail = fail;
        _operation = operation;
        _deadline = deadline;
        IsSingleThread = false;
        LogRawPayload = false;
        MaxPackageSize = UaTcpTestServer.ChunkLength;
    }

    /// <summary>
    /// 等待放行后提交目标分块，或按配置交付取消和写入错误；此前的分块正常提交。
    /// </summary>
    public override void SendInput<TWriter>(ref TWriter writer, IRequestInfo requestInfo)
    {
        if (Interlocked.Increment(ref _observed) == _target)
        {
            Entered.TrySetResult();
            Release.Task.WaitAsync(_deadline).GetAwaiter().GetResult();
            if (_fail)
            {
                _operation.ThrowIfCancellationRequested();
                throw new IOException("Injected UA chunk submission failure.");
            }
        }
        base.SendInput(ref writer, requestInfo);
    }

    /// <summary>
    /// 仅为当前真实对端接收完整帧，服务及 UASC 仍交给原客户端公开调用链。
    /// </summary>
    protected override FilterResult Filter<TReader>(ref TReader byteBlock, bool beCached, ref UaTcpMessage request)
    {
        if (byteBlock.BytesRemaining < TcpHeaderLength)
        {
            return FilterResult.Cache;
        }
        Span<byte> bytes = stackalloc byte[TcpHeaderLength];
        byteBlock.TotalSequence.Slice(byteBlock.BytesRead, TcpHeaderLength).CopyTo(bytes);
        var header = UaTcpHeader.Read(bytes, UaTcpTestServer.ChunkLength);
        if (byteBlock.BytesRemaining < header.Length)
        {
            return FilterResult.Cache;
        }
        var frame = byteBlock.TotalSequence.Slice(byteBlock.BytesRead, header.Length).ToArray();
        byteBlock.BytesRead += header.Length;
        request = new UaTcpMessage(header, frame);
        return FilterResult.Success;
    }
}
