using System;

namespace TGateway.OpcUa;

/// <summary>在单条消息内保留四个近期不可变文本，固定字段不持有输入字节。</summary>
internal struct UaRecentStringCache
{
    /// <summary>固定四项覆盖少量字段轮转，写入游标通过掩码限制在槽位范围内。</summary>
    private const int Capacity = 4;

    /// <summary>首个已拥有文本，直接字段访问避免动态索引检查。</summary>
    private string? _first;

    /// <summary>第二个已拥有文本。</summary>
    private string? _second;

    /// <summary>第三个已拥有文本。</summary>
    private string? _third;

    /// <summary>第四个已拥有文本。</summary>
    private string? _fourth;

    /// <summary>下次未命中的文本只覆盖一个字段，避免每次插入移动全部引用。</summary>
    private int _next;

    /// <summary>依次核对已拥有的完整文本，命中不移动引用，未填充字段直接结束。</summary>
    internal readonly string? Find(ReadOnlySpan<byte> bytes)
    {
        if (_first == null || UaBinaryReader.MatchesText(bytes, _first)) return _first;
        if (_second == null || UaBinaryReader.MatchesText(bytes, _second)) return _second;
        if (_third == null || UaBinaryReader.MatchesText(bytes, _third)) return _third;
        return _fourth != null && UaBinaryReader.MatchesText(bytes, _fourth) ? _fourth : null;
    }

    /// <summary>已有引用只读命中，新引用按环形顺序覆盖一个字段，空间始终固定。</summary>
    internal void Remember(string value)
    {
        if (ReferenceEquals(_first, value) || ReferenceEquals(_second, value)
            || ReferenceEquals(_third, value) || ReferenceEquals(_fourth, value)) return;
        switch (_next)
        {
            case 0: _first = value; break;
            case 1: _second = value; break;
            case 2: _third = value; break;
            default: _fourth = value; break;
        }
        _next = (_next + 1) & (Capacity - 1);
    }
}
