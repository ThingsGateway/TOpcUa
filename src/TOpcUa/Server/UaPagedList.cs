using System;
using System.Collections.Generic;

namespace TOpcUa;

/// <summary>按插入序号定位的分块数组，事务修改只复制命中的块。</summary>
internal sealed class UaPagedList<T>
{
    /// <summary>块大小控制稀疏事务复制量，连续数组避免逐元素树节点。</summary>
    private const int PageSize = 32;
    /// <summary>未填满的末块从小容量增长，短分组和不足整块的邻接表不复制空余位置。</summary>
    private const int InitialPageSize = 16;
    /// <summary>按顺序持有全部数据块，快照仅复制该目录。</summary>
    private readonly List<T[]> _pages;
    /// <summary>当前目录独占的块可原地写入。</summary>
    private bool[] _owned;
    /// <summary>创建空列表，首项到达后才分配数据块。</summary>
    internal UaPagedList() { _pages = new(); _owned = Array.Empty<bool>(); }
    /// <summary>双方共享原数据块，后续各自首次写入时复制。</summary>
    private UaPagedList(UaPagedList<T> source)
    {
        _pages = new(source._pages);
        _owned = new bool[source._owned.Length];
        Array.Clear(source._owned);
        Count = source.Count;
    }
    /// <summary>已分配的逻辑序号数量，删除标记仍占据原位置。</summary>
    internal int Count { get; private set; }
    /// <summary>读取固定序号或分离对应数据块后写入。</summary>
    internal T this[int index]
    {
        get => _pages[index / PageSize][index % PageSize];
        set
        {
            var page = index / PageSize;
            if (!_owned[page]) { _pages[page] = (T[])_pages[page].Clone(); _owned[page] = true; }
            _pages[page][index % PageSize] = value;
        }
    }
    /// <summary>追加只改变末块，完整块继续在快照间共享。</summary>
    internal void Add(T value)
    {
        if (Count % PageSize == 0)
        {
            _pages.Add(new T[InitialPageSize]);
            if (_pages.Count > _owned.Length) Array.Resize(ref _owned, Math.Max(4, _owned.Length * 2));
            _owned[_pages.Count - 1] = true;
        }
        else if (Count % PageSize == _pages[^1].Length)
        {
            var page = new T[_pages[^1].Length * 2];
            _pages[^1].CopyTo(page, 0);
            _pages[^1] = page;
            _owned[_pages.Count - 1] = true;
        }
        this[Count++] = value;
    }
    /// <summary>为模型事务建立独立的块目录。</summary>
    internal UaPagedList<T> Clone() => new(this);
}
