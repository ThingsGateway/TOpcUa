using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>外部测试数据库的有界原始页，每次跨异步边界并显式记录输出和释放。</summary>
internal sealed class ExternalRawHistoryReader : IUaHistoryReader
{
    /// <summary>所属测试源记录外部读取成本。</summary>
    private readonly ExternalHistoryDataSource _owner;
    /// <summary>本查询窗实际选择的值，释放游标即解除引用。</summary>
    private UaDataValue[]? _values;
    /// <summary>数据库页长不随SDK一次请求放大。</summary>
    private readonly int _size;
    /// <summary>当前数据库范围的排他尾部，源只读取此窗口。</summary>
    private readonly int _end;
    /// <summary>只在整页构建成功后推进。</summary>
    private int _offset;
    /// <summary>外部游标的查询索引预算独立于源常驻预算。</summary>
    public long RetainedBytes => 128;

    /// <summary>接管源已固定的窗口，后继关闭源不改变当前读取。</summary>
    internal ExternalRawHistoryReader(ExternalHistoryDataSource owner, UaDataValue[] values, int start, int end, int size)
    {
        _owner = owner;
        _values = values;
        _size = size;
        _offset = start;
        _end = end;
    }

    /// <summary>交付独占页和值图，消费者修改页面不会污染下一页。</summary>
    public async ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_values == null, this);
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (_owner.ReadFailure is { } failure) throw failure;
        var count = Math.Min(Math.Min(maximumValues, _size), _end - _offset);
        var page = new UaDataValue[count];
        for (var index = 0; index < count; index++) page[index] = UaValueOperations.Clone(_values![_offset + index]);
        _offset += count;
        _owner.ReadValues += count;
        var result = new UaHistoryPage(page, null, _offset < _end);
        return _owner.TransformPage?.Invoke(result) ?? result;
    }

    /// <summary>重复释放不会重复归还源的活动游标计数。</summary>
    public void Dispose()
    {
        if (_values == null) return;
        _values = null;
        _owner.ReadersDisposed++;
    }
}
