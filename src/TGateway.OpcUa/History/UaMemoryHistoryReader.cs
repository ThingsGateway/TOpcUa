using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 稳定历史快照的逐页解码器，记录正文在存储更新后仍保持不可变。
/// </summary>
internal sealed class UaMemoryHistoryReader : IUaHistoryReader
{
    /// <summary>
    /// 游标独占记录引用数组，释放后清空以允许旧正文回收。
    /// </summary>
    private UaHistoryRecord[]? _records;

    /// <summary>
    /// 修改读取始终返回平行的修改信息数组，即使本页为空也保留其类型身份。
    /// </summary>
    private readonly bool _modified;

    /// <summary>
    /// 只有完整解码成功后推进的位置，取消不能交付半页。
    /// </summary>
    private int _offset;

    /// <summary>
    /// 正文、数组引用及修改元数据按保守上界计量，供会话在公布 Token 前执行预算检查。
    /// </summary>
    public long RetainedBytes { get; }

    /// <summary>
    /// 接管内部不可变记录引用，不将原始可变数据值借给消费者。
    /// </summary>
    internal UaMemoryHistoryReader(UaHistoryRecord[] records, bool modified)
    {
        _records = records;
        _modified = modified;
        long bytes = (long)records.Length * IntPtr.Size;
        foreach (var record in records)
            bytes = checked(bytes + record.Body.Length + 64L + (long)(record.Modification?.UserName?.Length ?? 0) * sizeof(char));
        RetainedBytes = bytes;
    }

    /// <summary>
    /// 每页解码只分配实际交付值，修改信息不暴露存储内的可变生成模型对象。
    /// </summary>
    public ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_records == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        var records = _records!;
        var count = Math.Min(maximumValues, records.Length - _offset);
        var values = new UaDataValue[count];
        var modifications = _modified ? new ModificationInfo[count] : null;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[_offset + index];
            values[index] = record.Decode();
            if (modifications != null)
            {
                var context = record.Modification!.Value;
                modifications[index] = new ModificationInfo { ModificationTime = context.ModificationTime,
                    UpdateType = record.UpdateType, UserName = context.UserName };
            }
        }
        _offset += count;
        return ValueTask.FromResult(new UaHistoryPage(values, modifications, _offset < records.Length));
    }

    /// <summary>
    /// 只释放本游标的快照引用，不清除存储或其它游标仍拥有的历史正文。
    /// </summary>
    public void Dispose() => _records = null;
}
