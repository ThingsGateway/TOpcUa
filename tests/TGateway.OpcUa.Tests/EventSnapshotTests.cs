using System;
using System.Buffers;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 检查固定标准字段与业务字段经过事件构造、配置替换和检查点后仍保持身份与独占正文。
/// </summary>
public sealed class EventSnapshotTests
{
    /// <summary>
    /// 小事件和最大宽度事件使用相同字段合同，容量预分配不能丢字段或共享外部数组。
    /// </summary>
    [TestCase(1)]
    [TestCase(8)]
    [TestCase(256)]
    public void ConstructionAndCheckpointKeepStandardFieldsAndOwnedValues(int fieldCount)
    {
        var fields = new UaEventField[fieldCount];
        for (var index = 0; index < fields.Length; index++)
            fields[index] = new UaEventField(new[] { new UaQualifiedName(1, "Field" + index) },
                new UaVariant(UaBuiltInType.Int32, new[] { index, index + 1 }, true));
        var eventId = new byte[] { 1, 2, 3, 4 };
        var time = DateTime.UnixEpoch.AddSeconds(1);
        var receiveTime = time.AddMilliseconds(100);
        var message = new UaLocalizedText("设备🙂", "zh-CN");
        var original = new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server, "source", time,
            message, 700, fields, receiveTime: receiveTime, eventId: eventId);
        eventId[0] = byte.MaxValue;
        ((int[])fields[0].Value.Value!)[0] = int.MinValue;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        original.WriteCheckpoint(ref writer);
        var bytes = output.WrittenSpan.ToArray();
        var reader = new UaBinaryReader(bytes);
        var restored = UaEvent.ReadCheckpoint(ref reader, new UaAddressSpace("urn:tests:event-snapshot"));
        reader.EnsureEnd();
        Array.Clear(bytes);
        foreach (var value in new[] { original, restored })
        {
            Assert.That(Read(value, "EventId").Value, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(Read(value, "EventType").Value, Is.EqualTo(UaNodeIds.BaseEventType));
            Assert.That(Read(value, "SourceNode").Value, Is.EqualTo(UaNodeIds.Server));
            Assert.That(Read(value, "SourceName").Value, Is.EqualTo("source"));
            Assert.That(Read(value, "Time").GetDateTime(), Is.EqualTo(time));
            Assert.That(Read(value, "ReceiveTime").GetDateTime(), Is.EqualTo(receiveTime));
            Assert.That(Read(value, "Message").Value, Is.EqualTo(message));
            Assert.That(Read(value, "Severity").GetUInt16(), Is.EqualTo(700));
            for (var index = 0; index < fields.Length; index++)
            {
                var selected = value.Read(UaEvent.FieldKey(fields[index].BrowsePath, UaAttributeIds.Value));
                Assert.That(selected.Type, Is.EqualTo(UaBuiltInType.Int32));
                Assert.That(selected.IsArray, Is.True);
                Assert.That(selected.Value, Is.EqualTo(new[] { index, index + 1 }));
            }
        }
        var replacement = new[] { 42, 43 };
        var configured = restored.WithConfigurationFields(new[] { new UaEventField(fields[0].BrowsePath,
            new UaVariant(UaBuiltInType.Int32, replacement, true)) });
        replacement[0] = -1;
        Assert.That(configured.Read(UaEvent.FieldKey(fields[0].BrowsePath, UaAttributeIds.Value)).Value,
            Is.EqualTo(new[] { 42, 43 }));
        Assert.That(restored.Read(UaEvent.FieldKey(fields[0].BrowsePath, UaAttributeIds.Value)).Value,
            Is.EqualTo(new[] { 0, 1 }));
        Assert.That(Read(configured, "EventId").Value, Is.EqualTo(Read(original, "EventId").Value));
        Assert.That(Read(configured, "Time").Value, Is.EqualTo(Read(original, "Time").Value));
    }

    /// <summary>
    /// 所有标准键继续拒绝被业务字段替换，不能因固定键复用绕过重复检查。
    /// </summary>
    [Test]
    public void StandardFieldsCannotBeReplaced()
    {
        foreach (var name in new[] { "EventId", "EventType", "SourceNode", "SourceName", "Time", "ReceiveTime", "Message", "Severity" })
        {
            var fields = new[] { new UaEventField(new[] { new UaQualifiedName(0, name) }, UaVariant.FromInt32(1)) };
            Assert.Throws<ArgumentException>(() => new UaEvent(UaNodeIds.BaseEventType, UaNodeIds.Server,
                "source", DateTime.UnixEpoch, new UaLocalizedText("message"), 700, fields));
        }
    }

    /// <summary>
    /// 通过正常限定路径读取标准字段，不读取事件实现中的键或字典状态。
    /// </summary>
    private static UaVariant Read(UaEvent value, string name)
        => value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, name) }, UaAttributeIds.Value));
}
