using System;
using System.Collections.Generic;
using System.Threading;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过正常采样和通知入口核对大值复制优化的校验、所有权、触发与动态权限合同。</summary>
[NonParallelizable]
public sealed class SamplingSnapshotTests
{
    /// <summary>各例推进同一可控单调时钟，不用真实等待模拟采样到期。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>每例持有实际节点目录，删除和同身份重建仍经过正常模型入口。</summary>
    private UaAddressSpace _space = null!;

    /// <summary>正常业务更新入口保留调用方数组，用于复现原地修改。</summary>
    private UaNode _node = null!;

    /// <summary>受测普通数据项不安装后台订阅调度器。</summary>
    private UaMonitoredItemState _item = null!;

    /// <summary>每例独立创建时钟和模型，避免节点身份或上一例快照影响本次行为。</summary>
    [SetUp]
    public void CreateState()
    {
        _clock = new HandshakeClock();
        _space = new UaAddressSpace("urn:sampling-snapshot");
    }

    /// <summary>平坦及递归数组的首尾元素修改都不能污染已排队的独占通知。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void InPlaceChangesRetainIndependentQueuedSnapshots(bool last)
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, bytes)));
        Assert.That(Sample(), Is.True);
        Assert.That(Sample(), Is.False);
        bytes[last ? bytes.Length - 1 : 0] = 9;
        Assert.That(Sample(), Is.True);
        bytes.AsSpan().Fill(7);
        Assert.That(_item.Take().Value.Value!.Value.Value, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        Assert.That(_item.Take().Value.Value!.Value.Value,
            Is.EqualTo(last ? new byte[] { 1, 2, 3, 9 } : new byte[] { 9, 2, 3, 4 }));
    }

    /// <summary>不同数组相同内容不产生通知；后续原地更改仍比较最后实际入队值。</summary>
    [Test]
    public void EqualReplacementDoesNotReplaceTheLastReportedBaseline()
    {
        var first = new[] { 1, 2, 3 };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Int32, first, true)));
        Assert.That(Sample(), Is.True);
        var second = new[] { 1, 2, 3 };
        _node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Int32, second, true)));
        Assert.That(Sample(), Is.False);
        first[0] = 8;
        second[2] = 4;
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.Value!.Value.Value, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(_item.Take().Value.Value!.Value.Value, Is.EqualTo(new[] { 1, 2, 4 }));
    }

    /// <summary>空引用、空数组和非空数组都保留存在性，不能错误复用前一正文。</summary>
    [TestCase(UaBuiltInType.Int32, true)]
    [TestCase(UaBuiltInType.ByteString, false)]
    public void NullEmptyAndNonemptyRemainDistinct(UaBuiltInType type, bool array)
    {
        object nonempty = array ? new[] { 1 } : new byte[] { 1 };
        object empty = array ? Array.Empty<int>() : Array.Empty<byte>();
        Create(new UaDataValue(new UaVariant(type, nonempty, array)));
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        foreach (var body in new object?[] { null, empty, nonempty, null })
        {
            _node.UpdateValue(new UaDataValue(new UaVariant(type, body, array)));
            Assert.That(Sample(), Is.True);
            Assert.That(_item.Take().Value.Value!.Value.Value, Is.EqualTo(body));
            Assert.That(Sample(), Is.False);
        }
    }

    /// <summary>矩阵维度逐次验证，合法改形报告新值，非法积保持错误通知而非命中旧正文。</summary>
    [Test]
    public void MatrixShapeChangesAndInvalidProductsAreObserved()
    {
        var body = new[] { 1, 2, 3, 4 };
        var dimensions = new[] { 2, 2 };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Int32, body, true, dimensions)));
        Assert.That(Sample(), Is.True);
        Assert.That(Sample(), Is.False);
        dimensions[0] = 1;
        dimensions[1] = 4;
        Assert.That(Sample(), Is.True);
        dimensions[1] = 3;
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.Value!.Value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(_item.Take().Value.Value!.Value.Dimensions, Is.EqualTo(new[] { 1, 4 }));
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        dimensions[1] = 4;
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.Value!.Value.Dimensions, Is.EqualTo(new[] { 1, 4 }));
    }

    /// <summary>状态或来源时标触发的两个通知有各自正文，不因内容相同而共享可修改数组。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ReportedMetadataChangesDoNotShareMutableBodies(bool timestamp)
    {
        var body = new[] { 1, 2, 3 };
        var initial = new UaDataValue(new UaVariant(UaBuiltInType.Int32, body, true),
            SourceTimestamp: DateTime.UnixEpoch, SourcePicoseconds: 1);
        Create(initial, DataChangeTrigger.StatusValueTimestamp);
        Assert.That(Sample(), Is.True);
        Assert.That(Sample(), Is.False);
        var updated = timestamp ? initial with { SourcePicoseconds = 2 }
            : initial with { StatusCode = UaStatusCodes.Uncertain };
        _node.UpdateValue(updated);
        Assert.That(Sample(), Is.True);
        var first = _item.Take().Value;
        var second = _item.Take().Value;
        var firstBody = (int[])first.Value!.Value.Value!;
        var secondBody = (int[])second.Value!.Value.Value!;
        Assert.That(secondBody, Is.Not.SameAs(firstBody));
        firstBody[0] = 99;
        Assert.That(secondBody, Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(second.StatusCode, Is.EqualTo(updated.StatusCode));
        Assert.That(second.SourcePicoseconds, Is.EqualTo(updated.SourcePicoseconds));
    }

    /// <summary>服务器时标与普通触发下的来源时标不引入通知，但仍保留最后报告的重发正文。</summary>
    [Test]
    public void IgnoredTimestampsDoNotAdvanceTheReportedSnapshot()
    {
        var value = new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true),
            SourceTimestamp: DateTime.UnixEpoch, SourcePicoseconds: 1);
        Create(value);
        Assert.That(Sample(), Is.True);
        var first = _item.Take().Value;
        _node.UpdateValue(value with { SourceTimestamp = DateTime.UnixEpoch.AddSeconds(1), SourcePicoseconds = 2, ServerPicoseconds = 3 });
        Assert.That(Sample(), Is.False);
        _item.ResendData();
        var resend = _item.Take().Value;
        Assert.That(resend.SourceTimestamp, Is.EqualTo(first.SourceTimestamp));
        Assert.That(resend.SourcePicoseconds, Is.EqualTo(first.SourcePicoseconds));
        Assert.That(resend.ServerTimestamp, Is.EqualTo(first.ServerTimestamp));
        Assert.That(resend.ServerPicoseconds, Is.EqualTo(first.ServerPicoseconds));
    }

    /// <summary>无变化输入也先校验存储、长度和嵌套，Status过滤不能掩盖损坏的当前输入。</summary>
    [TestCase("storage", UaStatusCodes.BadTypeMismatch)]
    [TestCase("array", UaStatusCodes.BadEncodingLimitsExceeded)]
    [TestCase("bytes", UaStatusCodes.BadEncodingLimitsExceeded)]
    [TestCase("cycle", UaStatusCodes.BadEncodingLimitsExceeded)]
    public void StatusOnlyStillValidatesTheCompleteInput(string kind, uint expected)
    {
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true)), DataChangeTrigger.Status);
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        var invalid = kind switch
        {
            "storage" => new UaVariant(UaBuiltInType.Int32, new byte[] { 1 }, true),
            "array" => new UaVariant(UaBuiltInType.Int32, new int[UaEncodingLimits.Default.MaxArrayLength + 1], true),
            "bytes" => new UaVariant(UaBuiltInType.ByteString, new byte[UaEncodingLimits.Default.MaxByteStringLength + 1]),
            "cycle" => Cyclic(),
            _ => throw new InvalidOperationException("Unknown invalid input case.")
        };
        _node.UpdateValue(new UaDataValue(invalid));
        Assert.That(Sample(), Is.True);
        var error = _item.Take().Value;
        Assert.That(error.StatusCode, Is.EqualTo(expected));
        Assert.That(error.Value, Is.Null);
        _node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true)));
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>递归正文的累计复制预算仍共享，重复指向同一合法字节串不能绕过总限制。</summary>
    [Test]
    public void RecursiveInputStillUsesOneCumulativeBudget()
    {
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true)), DataChangeTrigger.Status);
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        var body = new byte[UaEncodingLimits.Default.MaxByteStringLength];
        _node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new[] { body, body, body, body }, true)));
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>递归数组始终独占嵌套字节串，不能将平坦复制快捷路径用于其中元素。</summary>
    [Test]
    public void RecursiveArraysKeepDeepOwnership()
    {
        var body = new byte[] { 1, 2 };
        var nested = new[] { new UaVariant(UaBuiltInType.ByteString, body) };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Variant, nested, true)));
        Assert.That(Sample(), Is.True);
        Assert.That(Sample(), Is.False);
        body[0] = 3;
        Assert.That(Sample(), Is.True);
        body[1] = 4;
        var first = (UaVariant[])_item.Take().Value.Value!.Value.Value!;
        var second = (UaVariant[])_item.Take().Value.Value!.Value.Value!;
        Assert.That(first[0].Value, Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(second[0].Value, Is.EqualTo(new byte[] { 3, 2 }));
    }

    /// <summary>死区仍以最后报告值为基线，连续未过阈值采样不能漂移基线。</summary>
    [Test]
    public void DeadbandKeepsTheLastEnqueuedArrayAsItsBaseline()
    {
        var body = new double[] { 0, 0 };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Double, body, true)),
            DataChangeTrigger.StatusValue, DeadbandType.Absolute, 10);
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        body[1] = 6;
        Assert.That(Sample(), Is.False);
        Assert.That(Sample(), Is.False);
        body[1] = 11;
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.Value!.Value.Value, Is.EqualTo(new double[] { 0, 11 }));
    }

    /// <summary>浮点相等规则与原内容比较一致，NaN有效负载和正负零不制造通知或移动基线。</summary>
    [Test]
    public void FloatingPointEquivalentRepresentationsRemainUnchanged()
    {
        var first = new[] { double.NaN, -0d };
        Create(new UaDataValue(new UaVariant(UaBuiltInType.Double, first, true)));
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        var changedBits = new[] { BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(double.NaN) ^ 1), 0d };
        _node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Double, changedBits, true)));
        Assert.That(Sample(), Is.False);
        _item.ResendData();
        var resend = (double[])_item.Take().Value.Value!.Value.Value!;
        Assert.That(BitConverter.DoubleToInt64Bits(resend[0]), Is.EqualTo(BitConverter.DoubleToInt64Bits(first[0])));
        Assert.That(BitConverter.DoubleToInt64Bits(resend[1]), Is.EqualTo(BitConverter.DoubleToInt64Bits(first[1])));
    }

    /// <summary>所有可直接复制的内置数组都用实际元素变更验证，源生成遗漏或类型误配会改变通知内容。</summary>
    [TestCaseSource(nameof(FlatArrayCases))]
    public void FlatArraysPreserveContentAndOwnership(UaVariant initial, UaVariant changed)
    {
        Create(new UaDataValue(initial));
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        _node.UpdateValue(new UaDataValue(UaValueOperations.Clone(initial)));
        Assert.That(Sample(), Is.False);
        _node.UpdateValue(new UaDataValue(changed));
        Assert.That(Sample(), Is.True);
        var notification = _item.Take().Value.Value!.Value;
        Assert.That(UaValueOperations.ContentEquals(notification, changed), Is.True);
        Assert.That(notification.Value, Is.Not.SameAs(changed.Value));
    }

    /// <summary>删除原节点后同标识的新节点不能继承旧项的快照或读取资格。</summary>
    [Test]
    public void RecreatedNodeDoesNotReuseRetiredBinding()
    {
        Create(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2 })));
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        Assert.That(_space.DeleteNode(new DeleteNodesItem { NodeId = _node.NodeId, DeleteTargetReferences = true }),
            Is.EqualTo(UaStatusCodes.Good));
        _space.AddNode(new UaNode(_node.NodeId, NodeClass.Variable, _node.BrowseName, default, UaNodeIds.ByteString,
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2 }))));
        Assert.That(Sample(), Is.False);
        var retired = _item.Take().Value;
        Assert.That(retired.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(retired.Value, Is.Null);
        Assert.That(Sample(), Is.False);
        Assert.That(_item.HasNotifications, Is.False);
    }

    /// <summary>动态读取器每次调用，且读取期间撤权后的二次授权不会泄漏旧快照。</summary>
    [Test]
    public void DynamicReaderRechecksAuthorizationBeforeReturningData()
    {
        var role = new UaNodeId("sampling-reader", 1);
        var roles = new[] { role };
        var revoke = false;
        var reads = 0;
        var value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, new byte[1024]));
        _space = new UaAddressSpace("urn:sampling-snapshot");
        var authorization = new UaAuthorizationContext(_space,
            new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref roles) }),
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:sampling-client", new UaNodeId("sampling-session")),
            MessageSecurityMode.SignAndEncrypt, _clock);
        Create(value, reader: () =>
        {
            reads++;
            if (revoke) Volatile.Write(ref roles, Array.Empty<UaNodeId>());
            return value;
        }, authorization: authorization,
            permissions: new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Read } });
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        var before = reads;
        Assert.That(Sample(), Is.False);
        Assert.That(reads, Is.EqualTo(before + 1));
        revoke = true;
        _ = Sample();
        var denied = _item.Take().Value;
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        revoke = false;
        Volatile.Write(ref roles, new[] { role });
        Assert.That(Sample(), Is.True);
        Assert.That(_item.Take().Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>字节串或矩阵保持不变时，重复采样不产生变更通知，分配总量应低于复制一次正文的成本。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void UnchangedLargeValuesStayWithinAllocationBudget(bool matrix)
    {
        const int elements = 16 * 1024, iterations = 128;
        var body = matrix ? new UaVariant(UaBuiltInType.Int32, new int[elements], true, new[] { 128, 128 })
            : new UaVariant(UaBuiltInType.ByteString, new byte[elements]);
        Create(new UaDataValue(body));
        Assert.That(Sample(), Is.True);
        _ = _item.Take();
        for (var index = 0; index < 32; index++) _ = Sample();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var changed = false;
        for (var index = 0; index < iterations; index++) changed |= Sample();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(changed, Is.False);
        Assert.That(allocated, Is.LessThanOrEqualTo(8192));
    }

    /// <summary>通过正常节点构建绑定数据项，过滤器始终使用源生成编码器。</summary>
    private void Create(UaDataValue value, DataChangeTrigger trigger = DataChangeTrigger.StatusValue,
        DeadbandType deadband = DeadbandType.None, double threshold = 0, Func<UaDataValue>? reader = null,
        UaAuthorizationContext? authorization = null, RolePermissionType[]? permissions = null)
    {
        _node = new UaNode(new UaNodeId("sampled-value", 1), NodeClass.Variable, new UaQualifiedName(1, "SampledValue"),
            default, UaNodeIds.BaseDataType, value, valueRank: UaValueRanks.Any,
            options: new UaNodeOptions { ValueReader = reader, RolePermissions = permissions });
        _space.AddNode(_node);
        _item = new UaMonitoredItemState(1, _node, _space, new MonitoredItemCreateRequest
        {
            ItemToMonitor = new ReadValueId { NodeId = _node.NodeId, AttributeId = UaAttributeIds.Value },
            MonitoringMode = MonitoringMode.Reporting,
            RequestedParameters = new MonitoringParameters
            {
                SamplingInterval = 1,
                QueueSize = 8,
                DiscardOldest = true,
                Filter = UaMessageEncoding.EncodeExtension(new DataChangeFilter
                { Trigger = trigger, DeadbandType = (uint)deadband, DeadbandValue = threshold })
            }
        }, TimestampsToReturn.Both, 1, new UaSubscriptionOptions { MinimumInterval = 1 }, _clock, authorization: authorization);
    }

    /// <summary>每次推进到下一实际采样周期，不能靠尚未到期取得零分配或无通知结果。</summary>
    private bool Sample()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return _item.Sample(_clock, _clock.GetTimestamp());
    }

    /// <summary>同一Variant数组递归引用自身，验证原有最大深度防护没有被快捷路径绕过。</summary>
    private static UaVariant Cyclic()
    {
        var values = new UaVariant[1];
        var value = new UaVariant(UaBuiltInType.Variant, values, true);
        values[0] = value;
        return value;
    }

    /// <summary>覆盖值类型、空文本、四种节点身份及复合不可变元素，测试数据不进入分配测量。</summary>
    private static IEnumerable<TestCaseData> FlatArrayCases()
    {
        yield return Flat(UaBuiltInType.Boolean, new[] { false }, new[] { true });
        yield return Flat(UaBuiltInType.SByte, new sbyte[] { 1 }, new sbyte[] { 2 });
        yield return Flat(UaBuiltInType.Byte, new byte[] { 1 }, new byte[] { 2 });
        yield return Flat(UaBuiltInType.Int16, new short[] { 1 }, new short[] { 2 });
        yield return Flat(UaBuiltInType.UInt16, new ushort[] { 1 }, new ushort[] { 2 });
        yield return Flat(UaBuiltInType.Int32, new[] { 1 }, new[] { 2 });
        yield return Flat(UaBuiltInType.UInt32, new uint[] { 1 }, new uint[] { 2 });
        yield return Flat(UaBuiltInType.Int64, new long[] { 1 }, new long[] { 2 });
        yield return Flat(UaBuiltInType.UInt64, new ulong[] { 1 }, new ulong[] { 2 });
        yield return Flat(UaBuiltInType.Float, new float[] { 1 }, new float[] { 2 });
        yield return Flat(UaBuiltInType.Double, new double[] { 1 }, new double[] { 2 });
        yield return Flat(UaBuiltInType.String, new string?[] { null, "first" }, new string?[] { null, "second" });
        yield return Flat(UaBuiltInType.DateTime, new[] { DateTime.UnixEpoch }, new[] { DateTime.UnixEpoch.AddTicks(1) });
        yield return Flat(UaBuiltInType.Guid, new[] { Guid.Empty }, new[] { Guid.Parse("47fb5ad1-c792-476a-b468-d374a760e152") });
        yield return Flat(UaBuiltInType.XmlElement, new[] { "<first/>" }, new[] { "<second/>" });
        yield return Flat(UaBuiltInType.NodeId, new[] { UaNodeIds.ObjectsFolder, new UaNodeId("first"), new UaNodeId(Guid.Empty), new UaNodeId(new byte[] { 1 }) },
            new[] { UaNodeIds.ObjectsFolder, new UaNodeId("second"), new UaNodeId(Guid.Empty), new UaNodeId(new byte[] { 1 }) });
        yield return Flat(UaBuiltInType.ExpandedNodeId, new[] { new UaExpandedNodeId(new UaNodeId("first"), "urn:first") },
            new[] { new UaExpandedNodeId(new UaNodeId("second"), "urn:second") });
        yield return Flat(UaBuiltInType.StatusCode, new[] { UaStatusCodes.Good }, new[] { UaStatusCodes.Uncertain });
        yield return Flat(UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(1, "first") }, new[] { new UaQualifiedName(1, "second") });
        yield return Flat(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("first", "en") }, new[] { new UaLocalizedText("second", "zh") });
    }

    /// <summary>保持每种类型的显式名称，测试结果可直接定位源生成分支。</summary>
    private static TestCaseData Flat(UaBuiltInType type, Array first, Array second)
        => new TestCaseData(new UaVariant(type, first, true), new UaVariant(type, second, true))
            .SetName($"FlatArraysPreserveContentAndOwnership({type})");
}
