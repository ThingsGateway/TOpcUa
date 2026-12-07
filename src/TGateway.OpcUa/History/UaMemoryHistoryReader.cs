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
        var count = PageCount(maximumValues, cancellationToken);
        var records = _records!;
        var values = new UaDataValue[count];
        var modifications = _modified ? new ModificationInfo[count] : null;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[_offset + index];
            values[index] = record.Decode();
            if (modifications != null)
            {
                modifications[index] = new ModificationInfo();
                SetModification(modifications[index], record);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        _offset += count;
        return ValueTask.FromResult(new UaHistoryPage(values, modifications, _offset < records.Length));
    }

    /// <summary>
    /// 网络页逐值应用读取选项并同步编码，修改元数据只借用一个对象；完整正文成功后才推进游标。
    /// </summary>
    internal (UaExtensionObject Body, int Count, bool HasMore) ReadEncoded(int maximumValues,
        Func<UaDataValue, UaDataValue> prepare, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        var count = PageCount(maximumValues, cancellationToken);
        var records = _records!;
        Func<int, UaDataValue> read = index =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return prepare(records[_offset + index].Decode());
        };
        using var buffer = UaMessageEncoding.CreateBuffer();
        var writer = new UaBinaryWriter(buffer);
        if (_modified)
        {
            var change = new ModificationInfo();
            UaProtocolCodec.WriteHistoryModifiedDataSequence(ref writer, count, read, count, index =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SetModification(change, records[_offset + index]);
                return change;
            });
        }
        else
            UaProtocolCodec.WriteHistoryDataSequence(ref writer, count, read);
        var body = UaMessageEncoding.CopyExtensionBody(
            _modified ? UaBinaryEncodingIds.HistoryModifiedData : UaBinaryEncodingIds.HistoryData, buffer.Span);
        cancellationToken.ThrowIfCancellationRequested();
        _offset += count;
        return (body, count, _offset < records.Length);
    }

    /// <summary>
    /// 两种交付方式共用页边界和准入检查，不在读取正文前改变当前位置。
    /// </summary>
    private int PageCount(int maximumValues, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_records == null, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumValues, 1);
        cancellationToken.ThrowIfCancellationRequested();
        return Math.Min(maximumValues, _records!.Length - _offset);
    }

    /// <summary>
    /// 独占页和同步编码使用同一条记录的作者、修改时间及操作种类。
    /// </summary>
    private static void SetModification(ModificationInfo target, UaHistoryRecord record)
    {
        var context = record.Modification!.Value;
        target.ModificationTime = context.ModificationTime;
        target.UpdateType = record.UpdateType;
        target.UserName = context.UserName;
    }

    /// <summary>
    /// 只释放本游标的快照引用，不清除存储或其它游标仍拥有的历史正文。
    /// </summary>
    public void Dispose() => _records = null;
}
