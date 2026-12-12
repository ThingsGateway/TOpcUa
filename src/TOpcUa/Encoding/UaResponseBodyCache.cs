using System;

namespace TOpcUa;

/// <summary>修改历史和事件通知保留有界只读基准；事件历史只复用仍由响应持有的基准，不延长正文存活。</summary>
internal sealed class UaResponseBodyCache
{
    /// <summary>短正文直接独占，大于上限的正文也不进入会话缓存。</summary>
    internal const int MinimumLength = 4 * 1024, MaximumLength = 128 * 1024;

    /// <summary>修改历史和事件通知分别保留完整基准和不可变位置表，替换后旧响应继续持有自己的数据。</summary>
    private (byte[]? Basis, ulong[]? Masks) _history, _events;

    /// <summary>事件历史的基准与位图仅弱关联；响应拥有数据，活动会话不会阻止已消费正文被回收。</summary>
    private (WeakReference<byte[]>? Basis, WeakReference<ulong[]>? Masks) _historyEvents;

    /// <summary>只在选择、替换或退役基准时持锁，差异比较和编码使用已捕获的不可变数组。</summary>
    private bool _retired;

    /// <summary>输入只在当前接收回调内借用，返回值持有独立基准或由本次正文拥有的替换值。</summary>
    internal UaExtensionObject Capture(UaNodeId id, ReadOnlySpan<byte> bytes, WeakReference<UaDecodedTextCache>? texts)
    {
        var historicalEvents = id.NumericIdentifier == Protocol.UaBinaryEncodingIds.HistoryEvent;
        ref var slot = ref (id.NumericIdentifier == Protocol.UaBinaryEncodingIds.HistoryModifiedData ? ref _history : ref _events);
        (byte[]? Basis, ulong[]? Masks) current;
        lock (this)
        {
            if (_retired) return new UaExtensionObject(id, (byte)UaExtensionObjectEncodings.Binary, bytes.ToArray());
            if (historicalEvents)
            {
                byte[]? capturedBasis = null;
                ulong[]? capturedMasks = null;
                _historyEvents.Basis?.TryGetTarget(out capturedBasis);
                _historyEvents.Masks?.TryGetTarget(out capturedMasks);
                current = (capturedBasis, capturedMasks);
            }
            else current = slot;
        }
        if (id.NumericIdentifier == Protocol.UaBinaryEncodingIds.HistoryModifiedData
            && UaHistoryBinaryBody.TryCapture(bytes) is { } history)
            return UaExtensionObject.FromHistoryBody(id, history, texts);
        if (current.Basis is { } basis && basis.Length == bytes.Length)
        {
            if (bytes.SequenceEqual(basis))
                return UaExtensionObject.FromOwnedBody(id, (byte)UaExtensionObjectEncodings.Binary, basis.AsMemory(), texts);
            if (UaSparseBody.TryCreate(basis, bytes, current.Masks) is { } sparse)
            {
                if (!ReferenceEquals(sparse.Masks, current.Masks))
                {
                    lock (this)
                    {
                        if (!_retired && historicalEvents && _historyEvents.Basis!.TryGetTarget(out var retained)
                            && ReferenceEquals(retained, basis))
                        {
                            if (_historyEvents.Masks == null) _historyEvents.Masks = new(sparse.Masks);
                            else _historyEvents.Masks.SetTarget(sparse.Masks);
                        }
                        else if (!_retired && !historicalEvents && ReferenceEquals(slot.Basis, basis) && ReferenceEquals(slot.Masks, current.Masks))
                            slot.Masks = sparse.Masks;
                    }
                }
                return UaExtensionObject.FromSparseBody(id, sparse, texts);
            }
        }
        var snapshot = bytes.ToArray();
        lock (this)
        {
            if (!_retired && historicalEvents)
            {
                if (_historyEvents.Basis == null) _historyEvents.Basis = new(snapshot);
                else _historyEvents.Basis.SetTarget(snapshot);
                _historyEvents.Masks = null;
            }
            else if (!_retired) slot = (snapshot, null);
        }
        return UaExtensionObject.FromOwnedBody(id, (byte)UaExtensionObjectEncodings.Binary, snapshot.AsMemory(), texts);
    }

    /// <summary>会话关闭或替换后立即解除全部基准，迟到响应仍可取得自己的快照。</summary>
    internal void Retire()
    {
        lock (this)
        {
            _retired = true;
            _history = _events = default;
            _historyEvents = default;
        }
    }
}
