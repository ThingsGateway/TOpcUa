using System;
using System.Threading;

namespace TGateway.OpcUa.Tests;

/// <summary>记录嵌套模型的真实编码次数，并可在已写入正文后触发业务编码异常。</summary>
internal sealed class UaObservedEncodingModel : IUaEncodable
{
    /// <summary>保留真实模型及其标准编码标识，成功输出仍能由正常协议解码器读取。</summary>
    private readonly IUaEncodable _model;

    /// <summary>编码回调跨任务运行时仍可读取实际执行次数。</summary>
    private int _encodingCalls;

    /// <summary>包装真实模型，不提前编码或物化其扩展正文。</summary>
    internal UaObservedEncodingModel(IUaEncodable model) => _model = model;

    /// <summary>使用原模型标识，避免将观察辅助对象定义成新的线上模型。</summary>
    public uint BinaryEncodingId => _model.BinaryEncodingId;

    /// <summary>正文完成前已经发生的每次真实编码都计数，异常也不能隐藏重复执行。</summary>
    internal int EncodingCalls => Volatile.Read(ref _encodingCalls);

    /// <summary>在真实模型已输出之后抛出，检查部分编码所持有额度的异常退场。</summary>
    internal Exception? FailureAfterEncode { get; init; }

    /// <summary>执行原模型编码一次，保留指定异常的对象身份供调用方核对。</summary>
    public void Encode(ref UaBinaryWriter writer)
    {
        Interlocked.Increment(ref _encodingCalls);
        _model.Encode(ref writer);
        if (FailureAfterEncode is { } failure) throw failure;
    }
}
