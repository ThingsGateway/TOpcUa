using System;
using System.Linq;
using NUnit.Framework;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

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
            rows[i] = new EventFieldList { ClientHandle = 3, EventFields = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, BitConverter.GetBytes((long)i)),
                UaVariant.FromInt32(7), UaVariant.FromInt32(8), UaVariant.FromDateTime(DateTime.UnixEpoch.AddTicks(i)),
                new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("batch")), UaVariant.FromUInt16(20)
            } };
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
        Assert.That(allocated, Is.LessThan(130_000), "The owned event page exceeded its allocation budget.");
    }
}
