using System;
using System.Buffers.Binary;

namespace TGateway.OpcUa;

/// <summary>缺失值开头的标量历史页可在私有正文中按行偏移读取，每个解码结果独立拥有自己的索引。</summary>
internal sealed class UaIndexedHistoryValues
{
    /// <summary>已脱离租赁输入且未公开的完整字节，持有时间与解码结果相同。</summary>
    private readonly ReadOnlyMemory<byte> _body;
    /// <summary>各行在完整正文内的位置，由实际读取器验证后记录。</summary>
    private readonly int[] _offsets;

    /// <summary>仅接收完整验证过的值页，任意索引都能重读同一份不可变数据。</summary>
    private UaIndexedHistoryValues(ReadOnlyMemory<byte> body, int[] offsets) => (_body, _offsets) = (body, offsets);

    /// <summary>小页与首行有值的规则数值列继续采用原有表示；此处只选择候选，不代替正文校验。</summary>
    internal static bool CanIndex(ReadOnlySpan<byte> body) => body.Length > sizeof(int)
        && BinaryPrimitives.ReadInt32LittleEndian(body) >= 8 && (body[sizeof(int)] & 1) == 0;

    /// <summary>用原始解码配额读取每一行。遇到需要独立持有的载体，展开前缀并保留后续真实对象。</summary>
    internal static UaHistoryValues Read(ReadOnlyMemory<byte> body, UaEncodingLimits? limits, UaDecodedTextCache? texts)
    {
        var reader = new UaBinaryReader(body, limits, false, responseTextCache: texts);
        reader.EnterStructure();
        var count = reader.ReadArrayLength(1);
        var offsets = new int[count];
        var page = new UaIndexedHistoryValues(body, offsets);
        for (var i = 0; i < count; i++)
        {
            offsets[i] = reader.Position;
            var value = reader.ReadDataValue();
            if (value.Value is null or { Type: UaBuiltInType.Double, IsArray: false }) continue;
            var values = new UaDataValue[count];
            for (var j = 0; j < i; j++) values[j] = page[j];
            values[i] = value;
            for (i++; i < count; i++) values[i] = reader.ReadDataValue();
            reader.ExitStructure();
            reader.EnsureEnd();
            return values;
        }
        reader.ExitStructure();
        reader.EnsureEnd();
        return new UaHistoryValues(page, count);
    }

    /// <summary>只重读预先验证的无值或 Double 行，日期、品质与皮秒继续由标准读取器还原。</summary>
    internal UaDataValue this[int index]
    {
        get
        {
            var start = _offsets[index];
            var end = index + 1 < _offsets.Length ? _offsets[index + 1] : _body.Length;
            var reader = new UaBinaryReader(_body.Span[start..end]);
            return reader.ReadDataValue();
        }
    }
}
