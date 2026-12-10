using System;
using System.Buffers;
using System.Runtime.InteropServices;

namespace TGateway.OpcUa;

/// <summary>持有稳定接收正文或待编码模型，首次公开数组访问后只保留独占快照。</summary>
internal sealed class UaExtensionBody
{
    /// <summary>按六十四位对象布局保守计入当前载体、数组头和尾部对齐。</summary>
    private const int BodyBytes = 48, ArrayHeaderBytes = 24, Alignment = 8;

    /// <summary>尚未物化时持有完整响应内的正文切片，发布数组后清空以免保留整帧。</summary>
    private ReadOnlyMemory<byte> _memory;

    /// <summary>保存分段正文、待编码模型或首次公开的可变数组，浅复制的扩展值共享此引用。</summary>
    private object? _storage;

    /// <summary>仅弱关联响应所属的解码作用域，公开正文可在会话退役后继续读取。</summary>
    private readonly WeakReference<UaDecodedTextCache>? _textCache;

    /// <summary>活动作用域可以复用短文本，已回收或释放的作用域不会被扩展正文重新建立。</summary>
    internal UaDecodedTextCache? TextCache => _textCache != null && _textCache.TryGetTarget(out var cache) ? cache : null;

    /// <summary>内部类型不对外暴露，使用自身监视器协调首次物化与同步解码快照。</summary>
    internal UaExtensionBody(ReadOnlyMemory<byte> memory, WeakReference<UaDecodedTextCache>? textCache = null)
    {
        _memory = memory;
        _textCache = textCache;
    }

    /// <summary>保存已经独占的数组和解码作用域，首次访问公开正文直接返回原数组。</summary>
    internal UaExtensionBody(byte[] array, WeakReference<UaDecodedTextCache> textCache)
    {
        _storage = array;
        _textCache = textCache;
    }

    /// <summary>跨帧扩展保留稳定段链，连续扩展继续使用原有轻量存储。</summary>
    internal UaExtensionBody(ReadOnlySequence<byte> sequence, WeakReference<UaDecodedTextCache>? textCache = null)
    {
        _storage = new UaSegmentedBody(sequence);
        _textCache = textCache;
    }

    /// <summary>私有差异快照的基准和替换字节均独立于接收缓冲，可在会话退役后继续解码。</summary>
    internal UaExtensionBody(UaSparseBody body, WeakReference<UaDecodedTextCache>? textCache)
    {
        _storage = body;
        _textCache = textCache;
    }

    /// <summary>规则历史的数值列和原始事务由响应独占，正常解码无需重建整个正文。</summary>
    internal UaExtensionBody(UaHistoryBinaryBody body, WeakReference<UaDecodedTextCache>? textCache)
    {
        _storage = body;
        _textCache = textCache;
    }

    /// <summary>只在公开数组发布前允许直接读取不可变列。</summary>
    internal UaHistoryBinaryBody? History
    {
        get { lock (this) return _storage as UaHistoryBinaryBody; }
    }

    /// <summary>发送模型在调用方保证稳定期间按需编码，公开正文物化后解除模型引用。</summary>
    internal UaExtensionBody(IUaEncodable model)
    {
        _storage = model;
    }

    /// <summary>在同一锁内选定模型或公开快照，编码期间由调用方保持模型稳定，避免嵌套模型交叉持锁。</summary>
    internal bool TryWriteModel(ref UaBinaryWriter writer, UaNodeId encodingId)
    {
        IUaEncodable model;
        lock (this)
        {
            if (_storage is not IUaEncodable current) return false;
            model = current;
        }
        writer.WriteNodeId(encodingId);
        writer.WriteByte((byte)UaExtensionObjectEncodings.Binary);
        writer.WriteModelBody(model);
        return true;
    }

    /// <summary>读取时捕获当前有效内存；返回后同步解码持有自己的内存值，不跨越租赁生命周期。</summary>
    internal ReadOnlyMemory<byte> Memory
    {
        get
        {
            lock (this)
                if (_storage is not (UaSegmentedBody or UaSparseBody or UaHistoryBinaryBody or IUaEncodable))
                    return _storage is byte[] array ? array : _memory;
            return GetArray();
        }
    }

    /// <summary>只有整份私有接收数组可以交给历史页长时间读取；公开数组发布后由普通解码器取得独立值。</summary>
    internal bool TryGetPrivateArray(out ReadOnlyMemory<byte> bytes)
    {
        lock (this)
        {
            bytes = _memory;
            return _storage == null && !bytes.IsEmpty && MemoryMarshal.TryGetArray(bytes, out var segment)
                && segment.Count == segment.Array!.Length;
        }
    }

    /// <summary>同步读取可捕获不可变的差异快照；公开数组发布后以其最新内容为准。</summary>
    internal UaSparseBody? Sparse
    {
        get { lock (this) return _storage as UaSparseBody; }
    }

    /// <summary>Binary专用解码可直接读取仍未物化的段链，物化后由普通数组路径观察最新内容。</summary>
    internal bool TryGetSequence(out ReadOnlySequence<byte> sequence)
    {
        lock (this)
        {
            if (_storage is UaSegmentedBody body)
            {
                sequence = body.Sequence;
                return true;
            }
            sequence = default;
            return false;
        }
    }

    /// <summary>保留量包括延后载体、独占数组和跨帧节点，防止分段优化绕过存活预算。</summary>
    internal long RetainedBytes
    {
        get
        {
            IUaEncodable? model;
            lock (this) model = _storage as IUaEncodable;
            if (model != null) _ = GetArray();
            lock (this)
            {
                if (_storage is UaSegmentedBody body) return BodyBytes + body.RetainedBytes;
                if (_storage is UaSparseBody sparse) return BodyBytes + sparse.RetainedBytes;
                if (_storage is UaHistoryBinaryBody history) return BodyBytes + history.RetainedBytes;
                var length = _storage is byte[] array ? array.Length
                    : MemoryMarshal.TryGetArray(_memory, out var buffer) ? buffer.Array?.Length ?? 0 : _memory.Length;
                return BodyBytes + ((ArrayHeaderBytes + (long)length + Alignment - 1) & -Alignment);
            }
        }
    }

    /// <summary>并发读取只发布一份公开数组，后续解码使用该数组并观察调用方修改。</summary>
    internal byte[] GetArray()
    {
        IUaEncodable? model;
        lock (this) model = _storage as IUaEncodable;
        if (model != null)
        {
            var encoded = UaMessageEncoding.EncodeExtension(model).Body!;
            lock (this)
            {
                if (_storage is byte[] published) return published;
                _storage = encoded;
                _memory = default;
                return encoded;
            }
        }
        lock (this)
        {
            if (_storage is not byte[] array)
            {
                if (_storage is UaHistoryBinaryBody history)
                    array = history.ToArray();
                else if (_storage is UaSparseBody sparse)
                {
                    array = GC.AllocateUninitializedArray<byte>(sparse.Length);
                    sparse.CopyTo(array);
                }
                else
                    array = _storage is UaSegmentedBody body ? body.Sequence.ToArray() : _memory.ToArray();
                _storage = array;
                _memory = default;
            }
            return array;
        }
    }
}
