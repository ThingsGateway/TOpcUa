using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>通过原公开解码入口完整物化历史与事件，并核对独占叶子和页内修改。</summary>
[NonParallelizable]
public sealed class OwnedPageAllocationTests
{
    /// <summary>规则时标和同一批审计记录应共享页内元数据，每个逻辑值仍可独立读取和替换。</summary>
    [Test]
    public void ModifiedPageKeepsEveryValueUnderOwnedPageBudget()
    {
        const int count = 1000;
        var start = DateTime.UnixEpoch;
        var values = Enumerable.Range(0, count).Select(i => new UaDataValue(UaVariant.FromDouble(i + 0.5),
            SourceTimestamp: start.AddTicks(i * 7L), ServerTimestamp: start)).ToArray();
        var changes = Enumerable.Range(0, count).Select(_ => new ModificationInfo
        { UpdateType = HistoryUpdateType.Replace, UserName = "operator", ModificationTime = start }).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData { DataValues = values, ModificationInfos = changes });
        _ = UaMessageEncoding.DecodeExtension(wire);
        var startBytes = GC.GetAllocatedBytesForCurrentThread();
        var page = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(wire)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        Assert.That(page.DataValues!.Length, Is.EqualTo(count));
        Assert.That(page.ModificationInfos!.Length, Is.EqualTo(count));
        for (var i = 0; i < count; i++)
        {
            Assert.That(page.DataValues[i], Is.EqualTo(values[i]));
            Assert.That(page.ModificationInfos[i].UserName, Is.EqualTo(changes[i].UserName));
        }
        page.DataValues[1] = new UaDataValue(UaVariant.FromInt32(3));
        page.ModificationInfos[1] = new ModificationInfo { UserName = "other" };
        Assert.That(page.DataValues[2], Is.EqualTo(values[2]));
        Assert.That(page.ModificationInfos[2].UserName, Is.EqualTo(changes[2].UserName));
        Assert.That(allocated, Is.LessThan(38_000), "The owned history page exceeded its allocation budget.");
    }

    /// <summary>重复事件列压缩后，每行的可变字节标识仍由本页独占，完整随机访问不依赖原始正文。</summary>
    [Test]
    public void EventPageKeepsAllFieldsAndIndependentBytesUnderOwnedPageBudget()
    {
        const int count = 1000;
        var rows = new EventFieldList[count];
        for (var i = 0; i < count; i++)
        {
            rows[i] = new EventFieldList
            {
                ClientHandle = 3,
                EventFields = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, BitConverter.GetBytes((long)i)),
                UaVariant.FromInt32(7), UaVariant.FromInt32(8), UaVariant.FromDateTime(DateTime.UnixEpoch.AddTicks(i)),
                new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("batch")), UaVariant.FromUInt16(20)
            }
            };
        }
        var wire = UaMessageEncoding.EncodeExtension(new EventNotificationList { Events = rows });
        _ = UaMessageEncoding.DecodeExtension(wire);
        var startBytes = GC.GetAllocatedBytesForCurrentThread();
        var page = (EventNotificationList)UaMessageEncoding.DecodeExtension(wire)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        Assert.That(page.Events!.Length, Is.EqualTo(count));
        for (var i = 0; i < count; i++)
        {
            var fields = page.Events[i].EventFields!;
            Assert.That(fields.Length, Is.EqualTo(6));
            Assert.That(BitConverter.ToInt64((byte[])fields[0].Value!), Is.EqualTo(i));
            Assert.That(fields[3].GetDateTime(), Is.EqualTo(DateTime.UnixEpoch.AddTicks(i)));
            Assert.That(fields[4].GetLocalizedText().Text, Is.EqualTo("batch"));
        }
        ((byte[])page.Events[1].EventFields![0].Value!)[0] = 93;
        page.Events[1].EventFields![2] = UaVariant.FromInt32(13);
        Assert.That(page.Events[0].EventFields![2].GetInt32(), Is.EqualTo(8));
        Assert.That(((byte[])page.Events[0].EventFields![0].Value!)[0], Is.Zero);
        Assert.That(allocated, Is.LessThan(105_000), "The owned event page exceeded its allocation budget.");
    }

    /// <summary>只保存紧凑行时整列继续存活，复制出所需字段后其他行的独占字节可以回收。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RetainingOneEventRowHonorsSelectedOwnership(bool copy)
    {
        var (retained, otherBytes) = RetainOneRow(copy);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Assert.That(otherBytes.TryGetTarget(out _), Is.EqualTo(!copy));
        Assert.That((byte[])retained[0].Value!, Is.EqualTo(new byte[] { 1 }));
        GC.KeepAlive(retained);
    }

    /// <summary>在独立调用帧内解码列页，使返回的那一行成为唯一可能保留其他行的强引用。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (System.Collections.Generic.IReadOnlyList<UaVariant> Row, WeakReference<byte[]> OtherBytes) RetainOneRow(bool copy)
    {
        var rows = Enumerable.Range(1, 32).Select(static id => new EventFieldList
        {
            ClientHandle = 1,
            EventFields = new[] { new UaVariant(UaBuiltInType.ByteString, new byte[] { (byte)id }) }
        }).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new EventNotificationList { Events = rows });
        var decoded = (EventNotificationList)UaMessageEncoding.DecodeExtension(wire)!;
        var first = decoded.Events![0].EventFields!;
        var last = (byte[])decoded.Events[^1].EventFields![0].Value!;
        return (copy ? first.ToArray() : first, new WeakReference<byte[]>(last));
    }

    /// <summary>行宽含空与缺失，列先只变化引用或原始位，再出现异构单元。重编码必须保留已读前缀和不同载体。</summary>
    [Test]
    public void MixedEventColumnsPreserveWireAndIndependentIdentities()
    {
        var rows = new EventFieldList[12];
        for (var i = 0; i < rows.Length; i++)
        {
            var fields = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, new byte[] { 7 }),
                UaVariant.FromDouble(i % 2 == 0 ? 0d : -0d),
                UaVariant.FromInt32(5)
            };
            if (i == 7) fields[0] = UaVariant.FromUInt32(9);
            if (i == 8) fields[1] = new UaVariant(UaBuiltInType.String, "变更");
            if (i == 9) fields[2] = new UaVariant(UaBuiltInType.Double, new[] { 4d, 5d }, true, new[] { 1, 2 });
            rows[i] = new EventFieldList
            {
                ClientHandle = (uint)i,
                EventFields = i switch
                { 1 => null, 2 => Array.Empty<UaVariant>(), 5 => fields[..1], _ => fields }
            };
        }
        var wire = UaMessageEncoding.EncodeExtension(new EventNotificationList { Events = rows });
        var decoded = (EventNotificationList)UaMessageEncoding.DecodeExtension(wire)!;
        Assert.That(UaMessageEncoding.EncodeExtension(decoded).Body, Is.EqualTo(wire.Body));
        var fields0 = decoded.Events![0].EventFields!;
        var fields4 = decoded.Events[4].EventFields!;
        var id0 = (byte[])fields0[0].Value!;
        var id4 = (byte[])fields4[0].Value!;
        Assert.That(id0, Is.Not.SameAs(id4));
        id0[0] = 23;
        Parallel.Invoke(() => fields0[1] = UaVariant.FromInt32(12), () => fields0[2] = UaVariant.FromInt32(13));
        Assert.That(id4[0], Is.EqualTo(7));
        Assert.That(fields0[1].GetInt32(), Is.EqualTo(12));
        Assert.That(fields0[2].GetInt32(), Is.EqualTo(13));
        Assert.That(fields4[2].GetInt32(), Is.EqualTo(5));
        Assert.That(((byte[])fields0[0].Value!), Is.SameAs(id0));
    }

    /// <summary>规则页中途改变源时间、品质和作者时，校验所有原始位与文本编码，并验证后继写入只改变选定行。</summary>
    [Test]
    public void IrregularHistoryPreservesPrefixAndAllWireFields()
    {
        var start = DateTime.UnixEpoch;
        var values = Enumerable.Range(0, 12).Select(i => new UaDataValue(
            UaVariant.FromDouble(i == 1 ? -0d : BitConverter.Int64BitsToDouble(0x7ff8000000000000L + i)),
            SourceTimestamp: start.AddTicks(i < 8 ? -7L * i : 1L), ServerTimestamp: start, SourcePicoseconds: 3)).ToArray();
        values[9] = new UaDataValue(null, UaStatusCodes.BadNoData);
        var infos = Enumerable.Range(0, 12).Select(i => new ModificationInfo
        {
            ModificationTime = start,
            UpdateType = i == 10 ? HistoryUpdateType.Delete : HistoryUpdateType.Replace,
            UserName = i < 8 ? "操作员" : i == 8 ? null : string.Empty
        }).ToArray();
        var wire = UaMessageEncoding.EncodeExtension(new HistoryModifiedData { DataValues = values, ModificationInfos = infos });
        var page = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(wire)!;
        Assert.That(UaMessageEncoding.EncodeExtension(page).Body, Is.EqualTo(wire.Body));
        page.DataValues![2] = new UaDataValue(UaVariant.FromUInt32(77));
        page.ModificationInfos![2] = new ModificationInfo { UserName = "复核" };
        Assert.That(page.DataValues[1].Value!.Value.GetDouble(), Is.EqualTo(-0d));
        Assert.That(page.ModificationInfos[1].UserName, Is.EqualTo("操作员"));
        Assert.That(page.ModificationInfos[8].UserName, Is.Null);
        Assert.That(page.ModificationInfos[9].UserName, Is.Empty);
    }

    /// <summary>两种文本编码都能保存压缩页的当前值、双时标、逐项修改记录和字段顺序，解码后仍可写回。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TextCodecsCanReadAndWriteMaterializedPages(bool xml)
    {
        var origin = DateTime.UnixEpoch;
        var raw = UaMessageEncoding.EncodeExtension(new HistoryModifiedData
        {
            DataValues = Enumerable.Range(0, 10).Select(i => new UaDataValue(UaVariant.FromDouble(i + 0.25),
                SourceTimestamp: origin.AddSeconds(i), ServerTimestamp: origin)).ToArray(),
            ModificationInfos = Enumerable.Repeat(new ModificationInfo
            {
                UserName = "编辑",
                ModificationTime = origin,
                UpdateType = HistoryUpdateType.Replace
            }, 10).ToArray()
        });
        var page = (HistoryModifiedData)UaMessageEncoding.DecodeExtension(raw)!;
        HistoryModifiedData restored;
        if (xml)
        {
            using var writer = new UaXmlWriter();
            UaXmlProtocolCodec.WriteHistoryModifiedData(writer, nameof(HistoryModifiedData), page);
            using var reader = new UaXmlReader(writer.GetEncodedBytes());
            restored = UaXmlProtocolCodec.ReadHistoryModifiedData(reader, nameof(HistoryModifiedData));
            reader.EnsureEnd();
        }
        else
        {
            using var writer = new UaJsonWriter();
            UaJsonProtocolCodec.WriteHistoryModifiedData(writer, page);
            var reader = new UaJsonReader(writer.GetEncodedBytes());
            restored = UaJsonProtocolCodec.ReadHistoryModifiedData(ref reader);
            reader.EnsureEnd();
        }
        Assert.That(UaMessageEncoding.EncodeExtension(restored).Body, Is.EqualTo(raw.Body));
        Parallel.Invoke(
            () => { page.DataValues![1] = default; page.ModificationInfos![1] = new ModificationInfo { UserName = "A" }; },
            () => { page.DataValues![2] = default; page.ModificationInfos![2] = new ModificationInfo { UserName = "B" }; });
        Assert.That(page.DataValues![1].Value, Is.Null);
        Assert.That(page.DataValues[2].Value, Is.Null);
        Assert.That(page.ModificationInfos![1].UserName, Is.EqualTo("A"));
        Assert.That(page.ModificationInfos[2].UserName, Is.EqualTo("B"));
        Assert.That(restored.ModificationInfos![2].UserName, Is.EqualTo("编辑"));
    }
}
