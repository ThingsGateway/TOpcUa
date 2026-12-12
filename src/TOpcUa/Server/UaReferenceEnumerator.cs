using System;
using System.Collections;
using System.Collections.Generic;

namespace TOpcUa;

/// <summary>按内联字段、数组或分块序号遍历有效引用，跳过已删除的空位置。</summary>
internal struct UaReferenceEnumerator : IEnumerator<UaReference>
{
    /// <summary>短表在模型锁内借用集合的内联关系或数组。</summary>
    private readonly UaReferenceCollection _collection;
    /// <summary>高扇出节点借用当前块目录。</summary>
    private readonly UaReferenceIndex? _large;
    /// <summary>本次遍历的序号上限。</summary>
    private readonly int _length;
    /// <summary>最近一次读取的插入序号。</summary>
    private int _position;
    /// <summary>当前有效关系。</summary>
    public UaReference Current { get; private set; }
    /// <summary>非泛型接口返回相同关系。</summary>
    object IEnumerator.Current => Current;
    /// <summary>调用方持有模型锁，遍历期间不改变集合。</summary>
    internal UaReferenceEnumerator(UaReferenceCollection collection, int count, UaReferenceIndex? large)
    {
        _collection = collection;
        _large = large;
        _length = large?.Length ?? count;
        _position = -1;
        Current = default;
    }
    /// <summary>跳过大表中已删除的位置，保持其余引用的插入顺序。</summary>
    public bool MoveNext()
    {
        while (++_position < _length)
        {
            var reference = _large == null ? _collection.At(_position) : _large.At(_position);
            if (reference.ReferenceTypeId.IsNull) continue;
            Current = reference;
            return true;
        }
        return false;
    }
    /// <summary>数组枚举不借用外部资源。</summary>
    public void Dispose() { }
    /// <summary>一次性邻接枚举不支持复位。</summary>
    void IEnumerator.Reset() => throw new NotSupportedException();
}
