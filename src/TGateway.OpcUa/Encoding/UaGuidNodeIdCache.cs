using System;
using System.Runtime.CompilerServices;

namespace TGateway.OpcUa;

/// <summary>在单个同步读取器内复用两个近期 GUID 节点的不可变载体，容量不随输入增长。</summary>
internal struct UaGuidNodeIdCache
{
    /// <summary>连续未命中时暂停比较，避免唯一值序列持续付出缓存维护成本。</summary>
    private const int MissLimit = 8;

    /// <summary>暂停后每三十二个 GUID 重新比较分布，发现近期身份重复时恢复连续复用。</summary>
    private const int ProbeInterval = 32;

    /// <summary>最近缓存的不同 GUID 节点，默认数值节点表示尚未缓存。</summary>
    private UaNodeId _last;

    /// <summary>前一个缓存的 GUID 节点，支持两种身份交替出现而不重复装箱。</summary>
    private UaNodeId _previous;

    /// <summary>连续未命中次数达到上限后保留饱和值，命中再恢复连续复用。</summary>
    private int _misses;

    /// <summary>唯一值序列中距离下一次缓存比较的元素数。</summary>
    private int _skip;

    /// <summary>完整解析后按命名空间和 GUID 尝试近期复用，连续未命中时保留直接构造路径。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal UaNodeId GetOrCreate(Guid identifier, ushort namespaceIndex)
    {
        if (_skip > 0)
        {
            _skip--;
            return new UaNodeId(identifier, namespaceIndex, _last);
        }
        if (_last.NamespaceIndex == namespaceIndex && _last.HasGuidIdentifier(identifier))
        {
            _misses = 0;
            return _last;
        }
        if (_previous.NamespaceIndex == namespaceIndex && _previous.HasGuidIdentifier(identifier))
        {
            _misses = 0;
            (_last, _previous) = (_previous, _last);
            return _last;
        }
        _previous = _last;
        _last = new UaNodeId(identifier, namespaceIndex, _last);
        if (_misses < MissLimit)
            _misses++;
        if (_misses == MissLimit)
            _skip = ProbeInterval - 1;
        return _last;
    }
}
