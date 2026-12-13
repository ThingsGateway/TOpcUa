using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>按真实事件过滤计划验证客户端专属保留、分支、刷新和检查点，不能修改共享的条件正文。</summary>
public sealed class ConditionFilteredRetainTests
{
    /// <summary>每例拥有独立标准模型与条件目录。</summary>
    private UaServer _server = null!;
    /// <summary>剩余时间和事件标记共用可推进时钟，不依赖线程休眠。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>只安装真实服务器标准模型，实例通过条件目录创建。</summary>
    [SetUp]
    public void CreateServer() { _clock = new HandshakeClock(); _server = new UaServer(timeProvider: _clock); }

    /// <summary>释放目录及它拥有的真实到期任务。</summary>
    [TearDown]
    public async Task ReleaseServer() => await _server.DisposeAsync();

    /// <summary>标准能力属性只在类型上，实例开关不能创建一个标准规定不存在的实例子节点。</summary>
    [Test]
    public void CapabilityIsATypePropertyAndTheInstanceSwitchDoesNotCreateAChild()
    {
        var condition = Alarm();
        Assert.That(_server.AddressSpace.TryGetNode(UaNodeIds.ConditionTypeSupportsFilteredRetain, out var capability), Is.True);
        Assert.That(capability!.Read(UaAttributeIds.Value).Value!.Value.GetBoolean(), Is.True);
        Assert.That(_server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Select(value => value.BrowseName.Name), Does.Not.Contain("SupportsFilteredRetain"));
    }

    /// <summary>离开范围的最后一条保留原EventId，后继范围外状态不重复清除；其他客户端及共享快照始终使用真实Retain。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ScopeExitIsClientSpecificAndOccursExactlyOncePerMatchingCycle(bool enabled)
    {
        var condition = Alarm(enabled: enabled);
        var narrow = State(Filter());
        var broad = State(Filter(1));
        var first = condition.SetActive(true, severity: 800);
        Assert.That(narrow.Enqueue(first.Event), Is.True);
        Assert.That(broad.Enqueue(first.Event), Is.True);
        Assert.That(Drain(narrow).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
        _ = Drain(broad);
        var outside = condition.SetActive(true, severity: 600);
        Assert.That(narrow.Enqueue(outside.Event), Is.EqualTo(enabled));
        Assert.That(broad.Enqueue(outside.Event), Is.True);
        var clear = Drain(narrow);
        Assert.That(clear, Has.Length.EqualTo(enabled ? 1 : 0));
        if (enabled)
        {
            Assert.That(clear[0].EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
            Assert.That(clear[0].EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(outside.EventId.ToArray()));
        }
        Assert.That(Drain(broad).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
        Assert.That(condition.Current.Retain, Is.True);
        Assert.That(narrow.Enqueue(condition.SetActive(true, severity: 500).Event), Is.False);
        Assert.That(narrow.HasNotifications, Is.False);
        Assert.That(narrow.Enqueue(condition.SetActive(true, severity: 900).Event), Is.True);
        Assert.That(Drain(narrow).Single().EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
        Assert.That(narrow.Enqueue(condition.SetActive(true, severity: 600).Event), Is.EqualTo(enabled));
    }

    /// <summary>先前服务器Retain=false的匹配事件也会建立范围，退出时仍准确给出一次清除。</summary>
    [Test]
    public void MatchingNonRetainedEventsStillEstablishOneTrailingNotification()
    {
        var condition = Alarm();
        var state = State(Filter());
        var normal = condition.SetActive(false, severity: 800);
        Assert.That(normal.Retain, Is.False);
        Assert.That(state.Enqueue(normal.Event), Is.True);
        _ = Drain(state);
        var next = condition.SetActive(false, severity: 600);
        Assert.That(state.Enqueue(next.Event), Is.True);
        var clear = Drain(state).Single();
        Assert.That(clear.EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        Assert.That(clear.EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(next.EventId.ToArray()));
        Assert.That(state.Enqueue(condition.SetActive(false, severity: 500).Event), Is.False);
    }

    /// <summary>当前和历史分支各自退出，确认旧分支不能消费当前分支的过滤范围或覆写它的确认位。</summary>
    [Test]
    public void HistoricalBranchesAndTheCurrentCycleKeepIndependentScopes()
    {
        var condition = Alarm(confirm: true);
        var first = condition.SetActive(true);
        condition.SetActive(false);
        condition.SetActive(true);
        var state = State(Filter(acknowledgement: true));
        state.BeginRefresh(state.PrepareRefresh(_server.Conditions.RetainedEvents(), 10));
        var initial = Drain(state);
        Assert.That(initial, Has.Length.EqualTo(4));
        var history = _server.Conditions.RetainedEvents().Single(value => !((UaNodeId)value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, "BranchId") }, UaAttributeIds.Value)).Value!).IsNull);
        var oldBranch = (UaNodeId)history.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, "BranchId") }, UaAttributeIds.Value)).Value!;
        condition.Execute(UaNodeIds.AcknowledgeableConditionTypeAcknowledge, new UaMethodContext
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            InputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, first.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) }
        });
        var acknowledged = _server.Conditions.RetainedEvents().Single(value => (UaNodeId)value.Read(UaEvent.FieldKey(new[] { new UaQualifiedName(0, "BranchId") }, UaAttributeIds.Value)).Value! == oldBranch);
        Assert.That(state.Enqueue(acknowledged), Is.True);
        var clear = Drain(state).Single();
        Assert.That(clear.EventFields![UaConditionEventLayout.BranchId].Value, Is.EqualTo(oldBranch));
        Assert.That(clear.EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        Assert.That(state.Enqueue(acknowledged), Is.False);
        Assert.That(condition.Current.Acked, Is.False);
        condition.Execute(UaNodeIds.AcknowledgeableConditionTypeAcknowledge, new UaMethodContext
        {
            ObjectId = condition.NodeId,
            MethodId = UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            InputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, condition.Current.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) }
        });
        Assert.That(state.Enqueue(condition.Current.Event), Is.True);
        Assert.That(Drain(state).Single().EventFields![UaConditionEventLayout.BranchId].Value, Is.EqualTo(default(UaNodeId)));
    }

    /// <summary>只换选择列保持范围，真正换where才丢弃旧范围；非法修改失败不破坏已跟踪状态。</summary>
    [TestCase("select")]
    [TestCase("where")]
    [TestCase("invalid")]
    public void FilterModificationChangesOnlyTheRelevantTrackingContract(string change)
    {
        var condition = Alarm();
        var state = State(Filter());
        Assert.That(state.Enqueue(condition.SetActive(true, severity: 800).Event), Is.True);
        _ = Drain(state);
        var filter = Filter(change == "where" ? (ushort)900 : (ushort)700);
        if (change == "select") filter.SelectClauses = filter.SelectClauses!.Reverse().ToArray();
        if (change == "invalid") filter.WhereClause!.Elements![0].FilterOperator = (FilterOperator)int.MaxValue;
        if (change == "invalid") Assert.Throws<UaMonitoringFilterException>(() => state.Configure(Parameters(filter), new UaSubscriptionOptions()));
        else state.Configure(Parameters(filter), new UaSubscriptionOptions());
        Assert.That(state.Enqueue(condition.SetActive(true, severity: 600).Event), Is.EqualTo(change != "where"));
        var values = Drain(state);
        Assert.That(values, Has.Length.EqualTo(change == "where" ? 0 : 1));
        if (change != "where")
        {
            var column = change == "select" ? UaConditionEventLayout.Count - 1 - UaConditionEventLayout.Retain : UaConditionEventLayout.Retain;
            Assert.That(values[0].EventFields![column].GetBoolean(), Is.False);
        }
    }

    /// <summary>未提交的刷新准备不得清除旧范围，提交后匹配快照重新建立范围并保留首尾边界。</summary>
    [Test]
    public void RefreshPreparationIsSideEffectFreeAndCommitReprimesTheMatchingSnapshot()
    {
        var condition = Alarm();
        var state = State(Filter());
        state.Enqueue(condition.SetActive(true, severity: 800).Event);
        _ = Drain(state);
        _ = state.PrepareRefresh(Array.Empty<UaEvent>(), 10);
        Assert.That(state.Enqueue(condition.SetActive(true, severity: 600).Event), Is.True);
        _ = Drain(state);
        var matching = condition.SetActive(true, severity: 800);
        state.BeginRefresh(state.PrepareRefresh(new[] { matching.Event }, 10));
        var outside = condition.SetActive(true, severity: 600);
        Assert.That(state.Enqueue(outside.Event), Is.True);
        var values = Drain(state);
        Assert.That(values.Select(value => value.EventFields![UaConditionEventLayout.EventType].Value),
            Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.OffNormalAlarmType, UaNodeIds.RefreshEndEventType, UaNodeIds.OffNormalAlarmType }));
        Assert.That(values[^1].EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        Assert.That(values[1].EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.True);
    }

    /// <summary>持久状态分别保留范围跟踪和已排队的客户端清除正文，恢复不能重新生成EventId或借用服务器Retain。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CheckpointsPreserveTrackingAndPendingClientSpecificClears(bool queuedClear)
    {
        var condition = Alarm();
        var state = State(Filter());
        state.Enqueue(condition.SetActive(true, severity: 800).Event);
        _ = Drain(state);
        var outside = condition.SetActive(true, severity: 600);
        if (queuedClear) state.Enqueue(outside.Event);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        state.WriteCheckpoint(ref writer);
        var restored = State(Filter());
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, 10);
        reader.EnsureEnd();
        if (!queuedClear) Assert.That(restored.Enqueue(outside.Event), Is.True);
        var clear = Drain(restored).Single();
        Assert.That(clear.EventFields![UaConditionEventLayout.Retain].GetBoolean(), Is.False);
        Assert.That(clear.EventFields![UaConditionEventLayout.EventId].Value, Is.EqualTo(outside.EventId.ToArray()));
        Assert.That(restored.Enqueue(outside.Event), Is.False);
        Assert.That(condition.Current.Retain, Is.True);
    }

    /// <summary>所有实例使用真实目录和独立业务身份，开关只影响过滤保留而不改变服务器激活和确认合同。</summary>
    private UaCondition Alarm(bool enabled = true, bool confirm = false) => _server.Conditions.Create(new UaConditionOptions
    { NodeId = new("filtered-alarm", 1), Name = "filtered-alarm", SupportsFilteredRetain = enabled, RequiresConfirmation = confirm });

    /// <summary>事件项使用正式where和选择计划，正文取自实际条件报告。</summary>
    private UaEventMonitoredItemState State(EventFilter filter)
    {
        var result = new UaEventMonitoredItemState(_server.AddressSpace, UaNodeIds.Server, _clock);
        result.Configure(Parameters(filter), new UaSubscriptionOptions());
        return result;
    }

    /// <summary>过滤条件可选择严重程度或确认状态，选择列始终使用客户端实际源生成布局。</summary>
    private static EventFilter Filter(ushort minimum = 700, bool acknowledgement = false)
    {
        var result = UaConditionCache.CreateFilter();
        var path = acknowledgement ? new[] { new UaQualifiedName(0, "AckedState"), new UaQualifiedName(0, "Id") } : new[] { new UaQualifiedName(0, "Severity") };
        result.WhereClause = new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = acknowledgement ? FilterOperator.Equals : FilterOperator.GreaterThanOrEqual,
            FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = acknowledgement ? UaNodeIds.AcknowledgeableConditionType : UaNodeIds.BaseEventType,
                    AttributeId = UaAttributeIds.Value, BrowsePath = path }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = acknowledgement ? UaVariant.FromBoolean(false) : UaVariant.FromUInt16(minimum) })
            }
        } }
        };
        return result;
    }

    /// <summary>固定足够保存本例完整事件序列的普通环，刷新预算仍独立核对。</summary>
    private static MonitoringParameters Parameters(EventFilter filter) => new()
    { QueueSize = 16, DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter) };

    /// <summary>直接消费实际投影，不在夹具中伪造Retain或事件身份。</summary>
    private static EventFieldList[] Drain(UaEventMonitoredItemState state)
    {
        var result = new List<EventFieldList>();
        while (state.HasNotifications) result.Add(state.Take(51));
        return result.ToArray();
    }
}
