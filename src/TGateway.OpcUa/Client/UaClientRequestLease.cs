using System;
using System.Buffers;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa;

/// <summary>在原请求状态机内持有数量资格，并在编码申请正文空间前预留字节资格。</summary>
internal sealed class UaClientRequestLease : IBufferWriter<byte>, IDisposable
{
    /// <summary>小字段共用一段逻辑预留，避免每个标量写入都争用请求关联锁。</summary>
    private const int ReservationIncrement = 1024;

    /// <summary>完整请求与正文资格共用客户端边界，释放后清除引用避免重复归还。</summary>
    private UaClient? _client;

    /// <summary>开通、取消和业务使用各自额度，取消触发的续期不会占用相同份额。</summary>
    private readonly UaClientRequestKind _kind;

    /// <summary>首次实际写入才租用缓冲，拒绝预留时不分配对应的大正文。</summary>
    private ByteBlock? _buffer;

    /// <summary>当前编码已预留的最大逻辑正文长度，包含申请后尚未Advance的区域。</summary>
    private int _reserved;

    /// <summary>模型扩展写出类型和编码标记后，原缓冲用于回填长度，嵌套正文仍经本租约预留。</summary>
    internal ByteBlock? EncodingBuffer => _buffer;

    /// <summary>在续期、等待源和编码前取得完整请求资格，构造时不租用编码缓冲。</summary>
    internal UaClientRequestLease(UaClient client, UaClientRequestKind kind)
    {
        client.EnterRequest(kind);
        _client = client;
        _kind = kind;
    }

    /// <summary>编码仍只执行一次，独占输出在整个异步发送期间由此租约持有。</summary>
    internal ByteBlock Encode(IUaServiceRequest request, in UaRequestHeaderSnapshot header, UaEncodingLimits limits)
    {
        UaMessageEncoding.WriteRequest(request, in header, this, limits);
        if (_reserved > _buffer!.Length)
        {
            _client!.ReleaseRequestBody(_reserved - _buffer.Length, _kind);
            _reserved = _buffer.Length;
        }
        return _buffer!;
    }

    /// <summary>写入完成后推进原缓冲游标，计费持续到最后一次发送消费结束。</summary>
    public void Advance(int count) => _buffer!.Advance(count);

    /// <summary>先取得逻辑正文资格，再允许原缓冲按需增长，失败时由同一租约释放已预留部分。</summary>
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return (_buffer ??= UaMessageEncoding.RentEncodingBuffer()).GetMemory(sizeHint);
    }

    /// <summary>Span与Memory遵守相同的预留顺序，生成的Binary编码器不另走无预算出口。</summary>
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return (_buffer ??= UaMessageEncoding.RentEncodingBuffer()).GetSpan(sizeHint);
    }

    /// <summary>仅增量预留尚未覆盖的逻辑长度，零长度写入不多占一字节，缓冲空闲容量不计为正文。</summary>
    private void Reserve(int sizeHint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        var required = checked((_buffer?.Position ?? 0) + sizeHint);
        if (required <= _reserved) return;
        var minimum = required - _reserved;
        var preferred = Math.Min(int.MaxValue - _reserved, Math.Max(minimum, ReservationIncrement));
        _reserved += _client!.ReserveRequestBody(minimum, preferred, _kind);
    }

    /// <summary>发送结束先清理归还原缓冲，再释放正文资格；等待响应仍保留数量资格。</summary>
    internal void ReleaseBody()
    {
        var buffer = _buffer;
        _buffer = null;
        try
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
        finally
        {
            if (_reserved != 0) _client!.ReleaseRequestBody(_reserved, _kind);
            _reserved = 0;
        }
    }

    /// <summary>原请求的finally结束后统一释放余下正文和数量资格，不另创建异步包装或完成任务。</summary>
    public void Dispose()
    {
        var client = _client;
        if (client == null) return;
        try { ReleaseBody(); }
        finally
        {
            _client = null;
            client.ReleaseRequest(_kind);
        }
    }
}
