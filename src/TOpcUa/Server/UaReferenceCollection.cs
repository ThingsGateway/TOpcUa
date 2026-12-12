using System;
using System.Collections;
using System.Collections.Generic;

namespace TOpcUa;

/// <summary>至多两条关系直接存于集合，较长邻接表使用数组，高扇出关系使用分块存储和身份索引。</summary>
internal sealed class UaReferenceCollection : IEnumerable<UaReference>
{
    /// <summary>常见节点最多两条边，小表达到上限后才建立查重索引。</summary>
    private const int MaximumSmallReferences = 64;
    /// <summary>普通变量的首条关系直接保存，避免逐节点分配短数组。</summary>
    private UaReference _first;
    /// <summary>普通变量的第二条关系与首条共同保留插入顺序。</summary>
    private UaReference _second;
    /// <summary>超过两条关系后使用连续数组，启用数组时清空内联副本。</summary>
    private UaReference[]? _small;
    /// <summary>内联字段或小数组中的有效关系数量。</summary>
    private int _count;
    /// <summary>仅高扇出节点分配的有序存储和辅助索引。</summary>
    private UaReferenceIndex? _large;
    /// <summary>当前存活的关系数。</summary>
    internal int Count => _large?.Count ?? _count;
    /// <summary>大表正向边的插入序号按引用类型分组，供版本属性定位。</summary>
    internal Dictionary<UaNodeId, UaPagedList<int>>? ForwardIndex => _large?.ForwardIndex;
    /// <summary>按插入位置读取当前存储，分块表中已删除的序号返回空关系。</summary>
    internal UaReference At(int order) => _large != null ? _large.At(order)
        : _small != null ? _small[order] : order == 0 ? _first : _second;

    /// <summary>小表复制内联关系及数组，大表只复制块目录，后续写入不会影响原图。</summary>
    internal UaReferenceCollection Clone() => new()
    {
        _first = _first,
        _second = _second,
        _small = _small == null ? null : (UaReference[])_small.Clone(),
        _count = _count,
        _large = _large?.Clone()
    };

    /// <summary>大表按完整关系身份查重，短表直接比较连续元素。</summary>
    internal bool Contains(UaReference reference)
    {
        if (_large != null) return _large.Contains(reference);
        return _small != null ? Array.IndexOf(_small, reference, 0, _count) >= 0
            : _count > 0 && _first == reference || _count > 1 && _second == reference;
    }

    /// <summary>调用方已验证唯一性，新增关系始终追加在现存关系之后。</summary>
    internal void Add(UaReference reference)
    {
        if (_large != null) { _large.Add(reference); return; }
        if (_count == MaximumSmallReferences)
        {
            _large = new();
            for (var index = 0; index < _count; index++) _large.Add(_small![index]);
            _small = null;
            _count = 0;
            _large.Add(reference);
            return;
        }
        if (_small == null)
        {
            if (_count == 0) { _first = reference; _count = 1; return; }
            if (_count == 1) { _second = reference; _count = 2; return; }
            _small = new UaReference[4];
            _small[0] = _first;
            _small[1] = _second;
            _first = _second = default;
        }
        else if (_count == _small.Length) Array.Resize(ref _small, _count * 2);
        _small[_count++] = reference;
    }

    /// <summary>删除保留其余关系的插入顺序，全部清空后释放大表存储。</summary>
    internal void Remove(UaReference reference)
    {
        if (_large != null)
        {
            _large.Remove(reference);
            if (_large.Count == 0) _large = null;
            return;
        }
        if (_small == null)
        {
            if (_count > 0 && _first == reference)
            {
                _first = _second;
                _second = default;
                _count--;
            }
            else if (_count > 1 && _second == reference) { _second = default; _count--; }
            return;
        }
        var index = Array.IndexOf(_small, reference, 0, _count);
        if (index < 0) return;
        Array.Copy(_small, index + 1, _small, index, --_count - index);
        _small[_count] = default;
        CompactSmall();
    }

    /// <summary>缩回两条以内时回收数组，剩余关系按原顺序移回集合字段。</summary>
    private void CompactSmall()
    {
        if (_small == null || _count > 2) return;
        _first = _count > 0 ? _small[0] : default;
        _second = _count > 1 ? _small[1] : default;
        _small = null;
    }

    /// <summary>批量删除先固定候选，避免压缩大表时改变当前枚举序号。</summary>
    internal void RemoveAll(Predicate<UaReference> matches)
    {
        if (_large == null)
        {
            if (_small == null)
            {
                var keepFirst = _count > 0 && !matches(_first);
                var keepSecond = _count > 1 && !matches(_second);
                _first = keepFirst ? _first : keepSecond ? _second : default;
                _second = keepFirst && keepSecond ? _second : default;
                _count = (keepFirst ? 1 : 0) + (keepSecond ? 1 : 0);
                return;
            }
            var kept = 0;
            for (var index = 0; index < _count; index++)
                if (!matches(_small![index])) _small![kept++] = _small![index];
            if (_small != null) Array.Clear(_small, kept, _count - kept);
            _count = kept;
            CompactSmall();
            return;
        }
        List<UaReference>? removed = null;
        foreach (var reference in this)
            if (matches(reference)) (removed ??= new()).Add(reference);
        if (removed != null) foreach (var reference in removed) Remove(reference);
    }

    /// <summary>按浏览顺序查找首个满足条件的关系。</summary>
    internal bool Exists(Predicate<UaReference> matches)
    {
        foreach (var reference in this) if (matches(reference)) return true;
        return false;
    }
    /// <summary>模型锁内枚举不创建接口包装。</summary>
    public UaReferenceEnumerator GetEnumerator() => new(this, _count, _large);
    /// <summary>显式泛型集合接口使用相同顺序。</summary>
    IEnumerator<UaReference> IEnumerable<UaReference>.GetEnumerator() => GetEnumerator();
    /// <summary>非泛型集合接口使用相同顺序。</summary>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
