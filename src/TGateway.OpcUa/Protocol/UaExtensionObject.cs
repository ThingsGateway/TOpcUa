using System;
using System.Buffers;

namespace TGateway.OpcUa;

/// <summary>
/// 原样保留扩展正文，None/Binary/XML可进入Binary线格式，Json仅保存文本专有的未知完整对象。
/// </summary>
public readonly record struct UaExtensionObject(UaNodeId EncodingId, byte Encoding = 0, byte[]? Body = null)
{
    /// <summary>公共构造保留原始数组身份，内部接收正文可先由稳定内存载体持有。</summary>
    private readonly object? _body = Body;

    /// <summary>公开正文按引用返回可变数组；同一值的浅副本共享相同数组身份。</summary>
    public byte[]? Body
    {
        get => _body is UaExtensionBody deferred ? deferred.GetArray() : (byte[]?)_body;
        init => _body = value;
    }

    /// <summary>内部同步解码可消费稳定切片，公开数组已经物化时直接观察该数组的当前内容。</summary>
    internal ReadOnlyMemory<byte>? EncodedBody => _body is UaExtensionBody deferred ? deferred.Memory
        : _body is byte[] array ? new ReadOnlyMemory<byte>(array) : (ReadOnlyMemory<byte>?)null;

    /// <summary>保留量计数读取实际载体，避免为统计内存先强制分配公开数组。</summary>
    internal UaExtensionBody? DeferredBody => _body as UaExtensionBody;

    /// <summary>接收者只对自身独占且保持有效的正文创建延后载体，不接受可复用通道缓冲。</summary>
    internal static UaExtensionObject FromOwnedBody(UaNodeId encodingId, byte encoding, ReadOnlyMemory<byte> body,
        WeakReference<UaDecodedTextCache>? textCache = null)
        => new(encodingId, encoding, new UaExtensionBody(body, textCache));

    /// <summary>同步复制后的正文保留原数组身份，并将弱关联的会话作用域交给后续扩展解码。</summary>
    internal static UaExtensionObject FromOwnedBody(UaNodeId encodingId, byte encoding, byte[] body,
        WeakReference<UaDecodedTextCache> textCache)
        => new(encodingId, encoding, new UaExtensionBody(body, textCache));

    /// <summary>跨帧正文继续持有独占数组组成的序列，首次公开Body时才建立连续副本。</summary>
    internal static UaExtensionObject FromOwnedBody(UaNodeId encodingId, byte encoding, ReadOnlySequence<byte> body,
        WeakReference<UaDecodedTextCache>? textCache = null)
        => new(encodingId, encoding, new UaExtensionBody(body, textCache));

    /// <summary>私有基准和差异一起保存准确的原始 Binary 正文，首次公开时发布当前响应自己的数组。</summary>
    internal static UaExtensionObject FromSparseBody(UaNodeId id, UaSparseBody body, WeakReference<UaDecodedTextCache>? texts)
        => new(id, (byte)UaExtensionObjectEncodings.Binary, new UaExtensionBody(body, texts));

    /// <summary>已逐行验证的修改历史保留能还原原字节的独占列。</summary>
    internal static UaExtensionObject FromHistoryBody(UaNodeId id, UaHistoryBinaryBody body, WeakReference<UaDecodedTextCache>? texts)
        => new(id, (byte)UaExtensionObjectEncodings.Binary, new UaExtensionBody(body, texts));

    /// <summary>
    /// 持有源生成模型并在发送时直接编码；发送完成前调用方不得修改模型。
    /// 首次读取 Body 时固定独占二进制快照，后续编码观察该数组的当前内容。
    /// </summary>
    public static UaExtensionObject FromModel(IUaEncodable value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new UaExtensionObject(new UaNodeId(value.BinaryEncodingId), (byte)UaExtensionObjectEncodings.Binary,
            new UaExtensionBody(value));
    }

    /// <summary>内部载体单独构造，公开构造函数继续按引用保存调用方数组。</summary>
    private UaExtensionObject(UaNodeId encodingId, byte encoding, UaExtensionBody body) : this(encodingId, encoding)
    {
        _body = body;
    }

    /// <summary>沿用字节数组的引用相等语义，延后正文在需要公开身份时只物化一次。</summary>
    public bool Equals(UaExtensionObject other) => EncodingId == other.EncodingId && Encoding == other.Encoding
        && ReferenceEquals(Body, other.Body);

    /// <summary>相等的浅副本使用相同数组身份计算哈希，正文内容修改不改变引用哈希。</summary>
    public override int GetHashCode() => HashCode.Combine(EncodingId, Encoding, Body);
}
