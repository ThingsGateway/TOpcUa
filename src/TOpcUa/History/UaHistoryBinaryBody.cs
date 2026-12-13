using System;
using System.Buffers.Binary;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>独占规则修改历史的数值位、双时标和一条重复的事务线记录，可还原精确正文或独立可写的模型。</summary>
internal sealed class UaHistoryBinaryBody
{
    /// <summary>两个掩码之后依次是 Double、源时间和服务时间，均为小端八字节。</summary>
    internal const int RowBytes = 2 + 3 * sizeof(long);
    /// <summary>DataValue 声明值、源时间和服务时间，Variant 声明标量 Double。</summary>
    internal const ushort RowHeader = 0x0d | ((ushort)UaBuiltInType.Double << 8);
    /// <summary>只读列保留每个 Double 的位模式，可供不同解码页共享。</summary>
    private readonly UaHistoryNumbers _numbers;
    /// <summary>完整事务线记录包括原始时间、枚举和带长度的作者文本。</summary>
    private readonly byte[] _record;
    /// <summary>规则列的首个源时间、相邻间隔和共同服务时间，保留协议原始刻度。</summary>
    private readonly long _start, _step, _server;

    /// <summary>仅在各行的线形态和时间以及每条修改记录都匹配后发布快照。</summary>
    private UaHistoryBinaryBody(UaHistoryNumbers numbers, byte[] record, long start, long step, long server)
        => (_numbers, _record, _start, _step, _server) = (numbers, record, start, step, server);

    /// <summary>完整线长度包括两个数组计数、全部数值行和全部修改记录。</summary>
    internal int Length => 2 * sizeof(int) + _numbers.Length * (RowBytes + _record.Length);
    /// <summary>计入载体、实际数值列和对齐后的原始事务数组。</summary>
    internal long RetainedBytes => 56L + _numbers.RetainedBytes + UaValueOperations.ArrayRetainedBytes(_record.Length, sizeof(byte));

    /// <summary>逐行核对线头、真实时间差及事务记录。其它形态保留通用正文路径，字段错误仍由调用方解码时报告。</summary>
    internal static UaHistoryBinaryBody? TryCapture(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2 * sizeof(int)) return null;
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (count < 8 || count > (bytes.Length - 2 * sizeof(int)) / (RowBytes + 16)) return null;
        var rows = bytes.Slice(sizeof(int), count * RowBytes);
        var records = bytes[(sizeof(int) + rows.Length)..];
        if (BinaryPrimitives.ReadInt32LittleEndian(records) != count) return null;
        records = records[sizeof(int)..];
        var width = records.Length / count;
        if (records.Length != count * width) return null;
        var record = records[..width];
        var nameLength = BinaryPrimitives.ReadInt32LittleEndian(record[12..]);
        if (nameLength < -1 || Math.Max(nameLength, 0) != width - 16) return null;
        if (!records[width..].SequenceEqual(records[..^width])) return null;

        var start = BinaryPrimitives.ReadInt64LittleEndian(rows[10..]);
        var step = unchecked(BinaryPrimitives.ReadInt64LittleEndian(rows[(RowBytes + 10)..]) - start);
        var server = BinaryPrimitives.ReadInt64LittleEndian(rows[18..]);
        var firstBits = BinaryPrimitives.ReadInt64LittleEndian(rows[2..]);
        var secondBits = BinaryPrimitives.ReadInt64LittleEndian(rows[(RowBytes + 2)..]);
        var first = BitConverter.Int64BitsToDouble(firstBits);
        var increment = firstBits == secondBits ? 0d : BitConverter.Int64BitsToDouble(secondBits) - first;
        var affine = double.IsFinite(increment);
        var previous = start;
        for (var i = 0; i < count; i++)
        {
            var row = rows[(i * RowBytes)..];
            var source = BinaryPrimitives.ReadInt64LittleEndian(row[10..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(row) != RowHeader || source <= 0
                || source >= DateTime.MaxValue.Ticks - UaBinaryWriter.DateTimeEpochTicks
                || (i != 0 && source - previous != step)
                || BinaryPrimitives.ReadInt64LittleEndian(row[18..]) != server) return null;
            previous = source;
            if (affine)
                affine = BinaryPrimitives.ReadInt64LittleEndian(row[2..]) ==
                    BitConverter.DoubleToInt64Bits(UaHistoryNumbers.Calculate(first, increment, i));
        }
        if (affine) return new UaHistoryBinaryBody(new UaHistoryNumbers(first, increment, count), record.ToArray(), start, step, server);
        var numbers = GC.AllocateUninitializedArray<double>(count);
        for (var i = 0; i < count; i++)
            numbers[i] = BinaryPrimitives.ReadDoubleLittleEndian(rows[(i * RowBytes + 2)..]);
        return new UaHistoryBinaryBody(new UaHistoryNumbers(numbers), record.ToArray(), start, step, server);
    }

    /// <summary>每次标准配额解码生成独立页，解码器验证事务字段，页在首次写入时展开自己的可变槽。</summary>
    internal HistoryModifiedData Decode(UaDecodedTextCache? texts)
    {
        var reader = new UaBinaryReader(_record.AsMemory(), null, false, responseTextCache: texts);
        var info = UaProtocolCodec.ReadModificationInfo(ref reader);
        reader.EnsureEnd();
        var first = new UaDataValue(UaVariant.FromDouble(_numbers[0]), SourceTimestamp: UaBinaryReader.DecodeDateTime(_start),
            ServerTimestamp: UaBinaryReader.DecodeDateTime(_server));
        return new HistoryModifiedData
        {
            DataValues = new UaHistoryValues(_numbers, first, _step),
            ModificationInfos = new UaHistoryModifications(info, _numbers.Length)
        };
    }

    /// <summary>重建完整原字节，包括原始服务时间哨兵、浮点位及未解释的事务文本。</summary>
    internal byte[] ToArray()
    {
        var bytes = GC.AllocateUninitializedArray<byte>(Length);
        var rows = bytes.AsSpan(sizeof(int));
        BinaryPrimitives.WriteInt32LittleEndian(bytes, _numbers.Length);
        for (var i = 0; i < _numbers.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(rows, RowHeader);
            BinaryPrimitives.WriteDoubleLittleEndian(rows[2..], _numbers[i]);
            BinaryPrimitives.WriteInt64LittleEndian(rows[10..], _start + _step * i);
            BinaryPrimitives.WriteInt64LittleEndian(rows[18..], _server);
            rows = rows[RowBytes..];
        }
        BinaryPrimitives.WriteInt32LittleEndian(rows, _numbers.Length);
        rows = rows[sizeof(int)..];
        for (var i = 0; i < _numbers.Length; i++)
        {
            _record.CopyTo(rows);
            rows = rows[_record.Length..];
        }
        return bytes;
    }
}
