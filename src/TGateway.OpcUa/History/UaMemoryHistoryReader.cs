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
    /// <summary>非空快照的游标实例与独占引用数组头部预留，元素引用另行计量。</summary>
    private const int SnapshotStorageOverhead = 96;

    /// <summary>记录实例、正文数组头及对齐空间，不包含正文内容和元素引用。</summary>
    private const int RecordStorageOverhead = 80;

    /// <summary>共享审计实例、作者字符串头和对齐空间，字符串内容另行计量。</summary>
    private const int ModificationStorageOverhead = 72;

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
        long bytes = records.Length == 0 ? 0 : SnapshotStorageOverhead + (long)records.Length * IntPtr.Size;
        UaHistoryModification? previous = null;
        foreach (var record in records)
        {
            bytes = checked(bytes + record.Body.Length + RecordStorageOverhead);
            var modification = record.Modification;
            if (modification != null && !ReferenceEquals(modification, previous))
                bytes = checked(bytes + ModificationStorageOverhead + (long)(modification.Context.UserName?.Length ?? 0) * sizeof(char));
            previous = modification;
        }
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
        return ReadEncoded(maximumValues, prepare, static (callback, value) => callback(value), cancellationToken);
    }

    /// <summary>
    /// 读取参数按调用传入并由静态回调消费，重入编码不覆盖另一页的参数或位置快照。
    /// </summary>
    internal (UaExtensionObject Body, int Count, bool HasMore) ReadEncoded<TState>(int maximumValues,
        TState prepareState, Func<TState, UaDataValue, UaDataValue> prepare, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        var count = PageCount(maximumValues, cancellationToken);
        var records = _records!;
        var state = (Records: records, Offset: _offset, PrepareState: prepareState, Prepare: prepare, Cancellation: cancellationToken,
            Change: _modified ? new ModificationInfo() : null);
        var buffer = UaMessageEncoding.RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer);
            if (_modified)
            {
                UaProtocolCodec.WriteHistoryModifiedDataSequence(ref writer, state, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    return state.Prepare(state.PrepareState, state.Records[state.Offset + index].Decode());
                }, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    SetModification(state.Change!, state.Records[state.Offset + index]);
                    return state.Change!;
                });
            }
            else
                UaProtocolCodec.WriteHistoryDataSequence(ref writer, state, count, static (state, index) =>
                {
                    state.Cancellation.ThrowIfCancellationRequested();
                    return state.Prepare(state.PrepareState, state.Records[state.Offset + index].Decode());
                });
            var body = UaMessageEncoding.CopyExtensionBody(
                _modified ? UaBinaryEncodingIds.HistoryModifiedData : UaBinaryEncodingIds.HistoryData, buffer.Span);
            cancellationToken.ThrowIfCancellationRequested();
            _offset += count;
            return (body, count, _offset < records.Length);
        }
        finally
        {
            UaMessageEncoding.ReturnEncodingBuffer(buffer);
        }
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
        var modification = record.Modification!;
        var context = modification.Context;
        target.ModificationTime = context.ModificationTime;
        target.UpdateType = modification.UpdateType;
        target.UserName = context.UserName;
    }

    /// <summary>
    /// 只释放本游标的快照引用，不清除存储或其它游标仍拥有的历史正文。
    /// </summary>
    public void Dispose() => _records = null;
}
