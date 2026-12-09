using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.QuickStart;

/// <summary>固定标量档案的窗口游标，只交付有限独占数组，取消前不提交新位置。</summary>
internal sealed class SampleHistoryValueReader : IUaHistoryReader
{
    /// <summary>示例用小页展示数据库翻页，不影响调用者配置的最终响应页长。</summary>
    private const int PageSize = 2;

    /// <summary>源档案由宿主持有，读者仅借用稳定数组。</summary>
    private UaDataValue[]? _values;

    /// <summary>窗口的排他终点。</summary>
    private readonly int _end;
    /// <summary>下一个尚未交付的位置，只在完整页构造成功后推进。</summary>
    private int _position;

    /// <summary>包括本游标和最大输出页，宿主共享档案由宿主控制生命周期。</summary>
    public long RetainedBytes => 128L + PageSize * Unsafe.SizeOf<UaDataValue>();

    /// <summary>只接收已经定位的稳定窗口，不物化整个窗口。</summary>
    internal SampleHistoryValueReader(UaDataValue[] values, int start, int end)
    {
        _values = values;
        _position = start;
        _end = end;
    }

    /// <summary>标量复制不含可变正文，后续页不会修改已返回的数组。</summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_values == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var count = Math.Min(Math.Min(maximumValues, PageSize), _end - _position);
        var result = new UaDataValue[count];
        Array.Copy(_values!, _position, result, 0, count);
        cancellationToken.ThrowIfCancellationRequested();
        _position += count;
        return ValueTask.FromResult(new UaHistoryPage(result, null, _position < _end));
    }

    /// <summary>释放本次借用，不改变其他查询所见档案。</summary>
    public void Dispose() => _values = null;
}
