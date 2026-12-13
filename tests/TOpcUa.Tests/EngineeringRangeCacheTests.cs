using System;
using System.Buffers;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>百分比死区必须观察当前工程范围正文、质量与访问资格，复用结果不能改变采样合同。</summary>
[NonParallelizable]
public sealed class EngineeringRangeCacheTests
{
    /// <summary>测试自身推进采样时刻，不依赖后台调度或真实延迟。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>当前数值独立于工程范围更新，便于验证严格大于阈值的通知条件。</summary>
    private UaNode _source = null!;

    /// <summary>保留真实属性节点，通过正常值更新或原数组修改改变范围。</summary>
    private UaNode _property = null!;

    /// <summary>通过现有业务内部入口采样，队列结果由标准通知提取入口核对。</summary>
    private UaMonitoredItemState _item = null!;

    /// <summary>两段正文中任一段就地变化都必须重新计算阈值，数组身份与模型版本保持不变。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void InPlaceBodyMutationChangesTheThreshold(bool changeHigh)
    {
        var extension = Binary(0, 100);
        Create(extension);
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(20)));
        Assert.That(Sample(), Is.False);
        var updated = changeHigh ? Binary(0, 50) : Binary(50, 100);
        updated.Body!.CopyTo(extension.Body!, 0);
        AssertSampleValue(20);
    }

    /// <summary>动态读取器每次仍被调用，同一节点和正文内容切换时不能使用过期阈值。</summary>
    [Test]
    public void DynamicReaderIsRecheckedOnEverySample()
    {
        var current = Value(Binary(0, 100));
        var reads = 0;
        Create(Binary(0, 100), () => { reads++; return current; });
        var before = reads;
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(20)));
        Assert.That(Sample(), Is.False);
        Assert.That(reads, Is.EqualTo(before + 1));
        current = Value(Binary(0, 50));
        AssertSampleValue(20);
        Assert.That(reads, Is.EqualTo(before + 2));
    }

    /// <summary>正文相同也必须先处理坏质量，恢复时重新产生当前值而非继续压制通知。</summary>
    [Test]
    public void BadQualityAndRecoveryDoNotReuseThePreviousStatus()
    {
        var extension = Binary(0, 100);
        Create(extension);
        _property.UpdateValue(Value(extension, UaStatusCodes.BadOutOfService));
        Assert.That(Sample(), Is.True);
        var failed = _item.Take().Value;
        Assert.That(failed.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfService));
        Assert.That(failed.Value, Is.Null);
        _property.UpdateValue(Value(extension));
        AssertSampleValue(10);
    }

    /// <summary>非有限、反向和溢出的边界不会成为有效缓存；失败后正常范围仍可恢复采样。</summary>
    [TestCase(double.NaN, 100)]
    [TestCase(0, double.PositiveInfinity)]
    [TestCase(100, 0)]
    [TestCase(-double.MaxValue, double.MaxValue)]
    public void InvalidBoundsAreRejectedAndCanRecover(double low, double high)
    {
        Create(Binary(0, 100));
        _property.UpdateValue(Value(Binary(low, high)));
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(UaStatusCodes.BadDeadbandFilterInvalid));
        _property.UpdateValue(Value(Binary(0, 100)));
        AssertSampleValue(10);
    }

    /// <summary>相同字节只有标准 Binary Range 身份才能命中，截断与尾随字节继续按解码错误报告。</summary>
    [TestCase("Unknown", UaStatusCodes.BadDeadbandFilterInvalid)]
    [TestCase("Namespace", UaStatusCodes.BadDeadbandFilterInvalid)]
    [TestCase("Missing", UaStatusCodes.BadDeadbandFilterInvalid)]
    [TestCase("Truncated", UaStatusCodes.BadDecodingError)]
    [TestCase("Trailing", UaStatusCodes.BadDecodingError)]
    public void InvalidEnvelopeCannotHitCachedBounds(string failure, uint status)
    {
        var extension = Binary(0, 100);
        Create(extension);
        extension = failure switch
        {
            "Unknown" => extension with { EncodingId = new UaNodeId(uint.MaxValue) },
            "Namespace" => extension with { EncodingId = new UaNodeId(UaBinaryEncodingIds.Range, 1) },
            "Missing" => extension with { Body = null },
            "Truncated" => extension with { Body = extension.Body![..^1] },
            "Trailing" => extension with { Body = new byte[extension.Body!.Length + 1] },
            _ => throw new InvalidOperationException("Unknown envelope case.")
        };
        _property.UpdateValue(Value(extension));
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(status));
    }

    /// <summary>XML及跨段正文沿用完整解码；回到连续正文后阈值仍依据当前内容。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AlternateEncodingPreservesCurrentRange(bool segmented)
    {
        Create(Binary(0, 100));
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(20)));
        _property.UpdateValue(Value(Alternate(0, 100, segmented)));
        Assert.That(Sample(), Is.False);
        _property.UpdateValue(Value(Alternate(0, 50, segmented)));
        AssertSampleValue(20);
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(30)));
        _property.UpdateValue(Value(Binary(0, 100)));
        Assert.That(Sample(), Is.False);
        _property.UpdateValue(Value(Binary(0, 50)));
        AssertSampleValue(30);
    }

    /// <summary>修改过滤器失败不能替换旧范围；无死区成功提交后不再读取已失效的附属属性。</summary>
    [Test]
    public void FailedConfigurationKeepsPreviousBindingAndSuccessfulRemovalDropsIt()
    {
        Create(Binary(0, 100));
        _property.UpdateValue(Value(Binary(100, 0)));
        var error = Assert.Throws<UaException>(() => _item.Configure(Parameters(DeadbandType.Percent),
            TimestampsToReturn.Both, 1, new UaSubscriptionOptions { MinimumInterval = 1 }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDeadbandFilterInvalid));
        _property.UpdateValue(Value(Binary(0, 50)));
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(20)));
        AssertSampleValue(20);
        _item.Configure(Parameters(DeadbandType.None), TimestampsToReturn.Both, 1,
            new UaSubscriptionOptions { MinimumInterval = 1 });
        _property.UpdateValue(Value(Binary(100, 0)));
        _source.UpdateValue(new UaDataValue(UaVariant.FromDouble(21)));
        AssertSampleValue(21);
    }

    /// <summary>稳定范围在真实到期采样中不再反复分配模型，预算可检出逐次重新解码的回归。</summary>
    [Test]
    public void RepeatedUnchangedSamplingHasBoundedAllocation()
    {
        Create(Binary(0, 100));
        for (var index = 0; index < 64; index++) _ = Sample();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var changed = false;
        for (var index = 0; index < 1024; index++) changed |= Sample();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(changed, Is.False);
        Assert.That(allocated, Is.LessThanOrEqualTo(8192));
    }

    /// <summary>有效Binary范围反复变化时仍只读取两个字段，不逐次分配Range模型。</summary>
    [Test]
    public void RepeatedChangingSamplingHasBoundedAllocation()
    {
        Create(Binary(0, 100));
        var first = Value(Binary(0, 100));
        var second = Value(Binary(0, 200));
        for (var index = 0; index < 64; index++)
        {
            _property.UpdateValue((index & 1) == 0 ? first : second);
            _ = Sample();
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var changed = false;
        for (var index = 0; index < 1024; index++)
        {
            _property.UpdateValue((index & 1) == 0 ? first : second);
            changed |= Sample();
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(changed, Is.False);
        Assert.That(allocated, Is.LessThanOrEqualTo(8192));
    }

    /// <summary>使用真实地址空间关联安装范围，首先验证正常初值已经经过被测路径。</summary>
    private void Create(UaExtensionObject extension, Func<UaDataValue>? reader = null)
    {
        _clock = new HandshakeClock();
        var space = new UaAddressSpace("urn:range-cache-tests");
        _source = new UaNode(new UaNodeId("value", 1), NodeClass.Variable, new UaQualifiedName(1, "Value"), default,
            UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(10)));
        _property = new UaNode(new UaNodeId("range", 1), NodeClass.Variable, new UaQualifiedName(0, "EURange"), default,
            UaNodeIds.Range, Value(extension), options: reader == null ? null : new UaNodeOptions { ValueReader = reader });
        space.AddNode(_source);
        space.AddNode(_property);
        space.AddReference(_source.NodeId, UaNodeIds.HasProperty, _property.NodeId);
        _item = new UaMonitoredItemState(1, _source, space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = _source.NodeId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = Parameters(DeadbandType.Percent)
        }, TimestampsToReturn.Both, 1, new UaSubscriptionOptions { MinimumInterval = 1 }, _clock);
        AssertSampleValue(10);
    }

    /// <summary>过滤器明确使用数值触发，避免状态触发掩盖死区内容变化。</summary>
    private static MonitoringParameters Parameters(DeadbandType deadband) => new()
    {
        SamplingInterval = 1,
        QueueSize = 1,
        Filter = UaMessageEncoding.EncodeExtension(new DataChangeFilter
        {
            Trigger = DataChangeTrigger.StatusValue,
            DeadbandType = (uint)deadband,
            DeadbandValue = deadband == DeadbandType.None ? 0 : 10
        })
    };

    /// <summary>使用标准生成编码器生成范围，测试不自行实现边界的二进制协议。</summary>
    private static UaExtensionObject Binary(double low, double high)
        => UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = low, High = high });

    /// <summary>构造正常属性值或带原始失败状态的同一扩展正文。</summary>
    private static UaDataValue Value(UaExtensionObject extension, uint status = UaStatusCodes.Good)
        => new(new UaVariant(UaBuiltInType.ExtensionObject, extension), status);

    /// <summary>跨段形式使用现有稳定段载体，XML使用生产编码器。</summary>
    private static UaExtensionObject Alternate(double low, double high, bool segmented)
    {
        if (!segmented) return UaXmlEncoding.EncodeExtension(new Protocol.Range { Low = low, High = high });
        var extension = Binary(low, high);
        var body = extension.Body!;
        var first = new UaMessageSegment(body.AsMemory(0, 7), 0);
        var last = first.Append(body.AsMemory(7));
        return UaExtensionObject.FromOwnedBody(extension.EncodingId, extension.Encoding,
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
    }

    /// <summary>所有采样都推进到下一周期，不能因尚未到期获得假阴性。</summary>
    private bool Sample()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return _item.Sample(_clock, _clock.GetTimestamp());
    }

    /// <summary>核对采样成功及最终通知质量与数值，不只检查队列长度。</summary>
    private void AssertSampleValue(double expected)
    {
        Assert.That(Sample(), Is.True);
        var value = _item.Take().Value;
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.GetDouble(), Is.EqualTo(expected));
    }
}
