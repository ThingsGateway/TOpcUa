using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace TOpcUa;

/// <summary>模型锁内使用分区哈希表，事务只复制实际写入的分区，避免每个键分配树节点。</summary>
internal sealed class UaCompactDictionary<TKey, TValue> : IReadOnlyDictionary<TKey, TValue> where TKey : notnull
{
    /// <summary>小模型从短目录开始，大模型复制前扩展，避免单次诊断更新复制数千个无关键。</summary>
    private const int PartitionCount = 256;
    /// <summary>每区超过目标密度时按四倍扩展，目录上限同时约束每次事务的固定复制量。</summary>
    private const int TargetPartitionEntries = 128, MaximumPartitionCount = 16384;
    /// <summary>短分区只保存连续键值，避免少量键也复制字典、桶和条目三个对象。</summary>
    private const int SmallPartitionLimit = 32;
    /// <summary>短分区保存键值数组，超过短表上限后才使用字典，空分区不分配存储。</summary>
    private readonly object?[] _partitions;
    /// <summary>短分区的有效键值数，大字典和空分区保持零。</summary>
    private readonly byte[] _smallCounts;
    /// <summary>快照共享分区在首次写入前复制，调用方持有同一模型锁。</summary>
    private readonly bool[] _owned;

    /// <summary>创建空目录，键相等语义沿用类型的默认比较器。</summary>
    internal UaCompactDictionary(int partitionCount = PartitionCount)
    {
        _partitions = new object?[partitionCount];
        _smallCounts = new byte[partitionCount];
        _owned = new bool[partitionCount];
    }

    /// <summary>复制目录并让双方在下次修改共享分区时取得独占副本。</summary>
    private UaCompactDictionary(UaCompactDictionary<TKey, TValue> source)
    {
        var partitionCount = source._partitions.Length;
        while (partitionCount < MaximumPartitionCount && source.Count > partitionCount * TargetPartitionEntries)
            partitionCount *= 4;
        if (partitionCount != source._partitions.Length)
        {
            _partitions = new object?[partitionCount];
            _smallCounts = new byte[partitionCount];
            _owned = new bool[partitionCount];
            foreach (var pair in source) Add(pair.Key, pair.Value);
            return;
        }
        _partitions = (object?[])source._partitions.Clone();
        _smallCounts = (byte[])source._smallCounts.Clone();
        _owned = new bool[source._owned.Length];
        Array.Clear(source._owned);
        Count = source.Count;
    }

    /// <summary>当前快照的键数，修改分区时一并维护。</summary>
    public int Count { get; private set; }
    /// <summary>枚举当前目录中的全部键，调用方持有模型锁。</summary>
    public IEnumerable<TKey> Keys { get { foreach (var pair in this) yield return pair.Key; } }
    /// <summary>枚举当前目录中的全部值，调用方持有模型锁。</summary>
    public IEnumerable<TValue> Values { get { foreach (var pair in this) yield return pair.Value; } }

    /// <summary>索引写入只分离目标分区，不改变其他快照已经看到的值。</summary>
    public TValue this[TKey key]
    {
        get => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        set => Set(key, value, false);
    }

    /// <summary>事务创建独立目录，稳定分区继续共享。</summary>
    internal UaCompactDictionary<TKey, TValue> Clone() => new(this);
    /// <summary>完整哈希先混合高低位，数值及字符串节点均匀分布到固定目录。</summary>
    private int Partition(TKey key)
    {
        var hash = (uint)EqualityComparer<TKey>.Default.GetHashCode(key);
        return (int)((hash ^ (hash >> 16)) & (uint)(_partitions.Length - 1));
    }

    /// <summary>大分区按需分离，之后的同分区写入继续复用独占字典。</summary>
    private Dictionary<TKey, TValue> WritableDictionary(int index, Dictionary<TKey, TValue> page)
    {
        if (!_owned[index]) _partitions[index] = page = new(page);
        _owned[index] = true;
        return page;
    }

    /// <summary>新键与已有键保持字典的明确重复拒绝语义。</summary>
    internal void Add(TKey key, TValue value) => Set(key, value, true);

    /// <summary>短分区线性查找后只复制实际存储，超过上限时一次转为哈希字典。</summary>
    private void Set(TKey key, TValue value, bool add)
    {
        var index = Partition(key);
        if (_partitions[index] is Dictionary<TKey, TValue> dictionary)
        {
            dictionary = WritableDictionary(index, dictionary);
            if (add) { dictionary.Add(key, value); Count++; }
            else if (dictionary.TryAdd(key, value)) Count++;
            else dictionary[key] = value;
            return;
        }
        var entries = (KeyValuePair<TKey, TValue>[]?)_partitions[index];
        var count = _smallCounts[index];
        var position = 0;
        while (position < count && !EqualityComparer<TKey>.Default.Equals(entries![position].Key, key)) position++;
        if (position < count && add) throw new ArgumentException("The key already exists.", nameof(key));
        if (position == count && count == SmallPartitionLimit)
        {
            dictionary = new Dictionary<TKey, TValue>(SmallPartitionLimit + 1);
            foreach (var item in entries!) dictionary.Add(item.Key, item.Value);
            dictionary.Add(key, value);
            _partitions[index] = dictionary;
            _smallCounts[index] = 0;
            _owned[index] = true;
            Count++;
            return;
        }
        if (entries == null || position == entries.Length)
        {
            var expanded = new KeyValuePair<TKey, TValue>[entries == null ? 2 : entries.Length * 2];
            entries?.CopyTo(expanded, 0);
            entries = expanded;
        }
        else if (!_owned[index]) entries = (KeyValuePair<TKey, TValue>[])entries.Clone();
        _partitions[index] = entries;
        _owned[index] = true;
        entries[position] = new(key, value);
        if (position == count) { _smallCounts[index]++; Count++; }
    }

    /// <summary>只删除确实存在的键，空分区及时释放。</summary>
    internal bool Remove(TKey key)
    {
        var index = Partition(key);
        if (_partitions[index] is Dictionary<TKey, TValue> dictionary)
        {
            if (!dictionary.ContainsKey(key)) return false;
            dictionary = WritableDictionary(index, dictionary);
            dictionary.Remove(key);
            Count--;
            if (dictionary.Count == 0) _partitions[index] = null;
            return true;
        }
        var entries = (KeyValuePair<TKey, TValue>[]?)_partitions[index];
        var count = _smallCounts[index];
        var position = 0;
        while (position < count && !EqualityComparer<TKey>.Default.Equals(entries![position].Key, key)) position++;
        if (position == count) return false;
        if (count == 1) _partitions[index] = null;
        else
        {
            if (!_owned[index]) _partitions[index] = entries = (KeyValuePair<TKey, TValue>[])entries!.Clone();
            Array.Copy(entries!, position + 1, entries!, position, count - position - 1);
            entries![count - 1] = default;
        }
        _smallCounts[index]--;
        _owned[index] = true;
        Count--;
        return true;
    }
    /// <summary>只读查询不改变分区的共享状态。</summary>
    public bool ContainsKey(TKey key) => TryGetValue(key, out _);
    /// <summary>直接定位分区，未命中保持默认输出。</summary>
    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        var index = Partition(key);
        if (_partitions[index] is Dictionary<TKey, TValue> dictionary) return dictionary.TryGetValue(key, out value);
        if (_partitions[index] is KeyValuePair<TKey, TValue>[] entries)
            for (var position = 0; position < _smallCounts[index]; position++)
                if (EqualityComparer<TKey>.Default.Equals(entries[position].Key, key))
                {
                    value = entries[position].Value;
                    return true;
                }
        value = default;
        return false;
    }

    /// <summary>直接遍历分区时不分配每项包装对象。</summary>
    public Enumerator GetEnumerator() => new(_partitions, _smallCounts);
    /// <summary>泛型接口沿用同一遍历顺序。</summary>
    IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => GetEnumerator();
    /// <summary>非泛型接口返回相同键值对。</summary>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>连续枚举非空分区，模型锁保证遍历期间没有原地写入。</summary>
    public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
    {
        /// <summary>本次枚举固定使用的分区目录。</summary>
        private readonly object?[] _pages;
        /// <summary>短分区的有效长度与目录属于同一快照。</summary>
        private readonly byte[] _counts;
        /// <summary>已经进入的最后一个分区。</summary>
        private int _page;
        /// <summary>当前字典的值类型迭代器。</summary>
        private Dictionary<TKey, TValue>.Enumerator _items;
        /// <summary>只有实际进入字典分区才调用迭代器，空分区不读取默认迭代器。</summary>
        private bool _inDictionary;
        /// <summary>当前短分区的连续存储及下一个元素位置。</summary>
        private KeyValuePair<TKey, TValue>[]? _small;
        /// <summary>当前短分区已经交付的元素数量。</summary>
        private int _position;
        /// <summary>两个存储分支共同交付当前键值。</summary>
        private KeyValuePair<TKey, TValue> _current;
        /// <summary>在首个分区前建立遍历状态。</summary>
        internal Enumerator(object?[] pages, byte[] counts)
        { _pages = pages; _counts = counts; _page = -1; _items = default; _inDictionary = false; _small = null; _position = 0; _current = default; }
        /// <summary>当前分区中的有效键值对。</summary>
        public KeyValuePair<TKey, TValue> Current => _current;
        /// <summary>非泛型消费者取得同一键值对。</summary>
        object IEnumerator.Current => Current;
        /// <summary>当前分区结束后跳过所有空分区。</summary>
        public bool MoveNext()
        {
            if (_page >= _pages.Length) return false;
            while (true)
            {
                if (_small != null)
                {
                    if (_position < _counts[_page]) { _current = _small[_position++]; return true; }
                    _small = null;
                }
                else if (_inDictionary && _items.MoveNext()) { _current = _items.Current; return true; }
                if (++_page >= _pages.Length) return false;
                _items = default;
                _inDictionary = false;
                _position = 0;
                if (_pages[_page] is KeyValuePair<TKey, TValue>[] entries) _small = entries;
                else if (_pages[_page] is Dictionary<TKey, TValue> items)
                { _items = items.GetEnumerator(); _inDictionary = true; }
            }
        }
        /// <summary>遍历状态没有外部资源。</summary>
        public void Dispose() => _items.Dispose();
        /// <summary>一次性模型枚举不支持复位。</summary>
        void IEnumerator.Reset() => throw new NotSupportedException();
    }
}
