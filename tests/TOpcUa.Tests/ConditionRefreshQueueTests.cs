using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>在真实事件状态上核对共用队列、重入快照与当前检查点格式的顺序及所有权。</summary>
public sealed class ConditionRefreshQueueTests
{
    /// <summary>选择字段固定为线上协议路径，各断言按同一布局读取。</summary>
    internal const int TypeColumn = 0, IdColumn = 1, SourceColumn = 2, NameColumn = 3;
    /// <summary>样本句柄及小队列边界不混入协议标识符。</summary>
    private const uint ClientHandle = 17, SmallCapacity = 2;
    /// <summary>测试准备上限覆盖标记与样本，不修改生产预算。</summary>
    private const int RefreshBudget = 32;
    /// <summary>每例独占标准地址空间与条件目录。</summary>
    private UaServer _server = null!;
    /// <summary>确定性时间只用于事件时间和标记创建。</summary>
    private HandshakeClock _clock = null!;

    /// <summary>创建未监听网络的真实服务器，不使用生产状态重置入口。</summary>
    [SetUp]
    public void CreateServer()
    {
        _clock = new HandshakeClock();
        _server = new UaServer("urn:condition-refresh-queue", _clock);
    }

    /// <summary>完整退出服务器拥有的条件及订阅资源。</summary>
    [TearDown]
    public async Task DisposeServer() => await _server.DisposeAsync();

    /// <summary>同一已准备序列的普通入队是共用模式的容量、方向、溢出及原身份对照。</summary>
    [TestCase(1u, false)]
    [TestCase(1u, true)]
    [TestCase(2u, false)]
    [TestCase(2u, true)]
    [TestCase(4u, false)]
    [TestCase(4u, true)]
    [TestCase(256u, false)]
    [TestCase(256u, true)]
    public void SharedRefreshMatchesOrdinaryRing(uint capacity, bool discardOldest)
    {
        var condition = Alarm();
        var first = Event("before");
        var retained = condition.SetActive(true).Event;
        var actual = State(capacity, discardOldest, true);
        var expected = State(capacity, discardOldest, false);
        actual.Enqueue(first);
        expected.Enqueue(first);
        var prepared = actual.PrepareRefresh(new[] { retained }, RefreshBudget);
        actual.BeginRefresh(prepared);
        foreach (var value in prepared.Events) expected.Enqueue(value!);
        Assert.That(actual.RefreshSlots, Is.Zero);
        var actualEvents = Drain(actual);
        var expectedEvents = Drain(expected);
        Assert.That(actualEvents.Select(static value => value.EventFields![TypeColumn].Value),
            Is.EqualTo(expectedEvents.Select(static value => value.EventFields![TypeColumn].Value)));
        Assert.That(actualEvents.Select(static value => value.EventFields![SourceColumn].Value),
            Is.EqualTo(expectedEvents.Select(static value => value.EventFields![SourceColumn].Value)));
        Assert.That(actualEvents.Where(static value => Type(value) != UaNodeIds.EventQueueOverflowEventType)
            .Select(static value => value.EventFields![IdColumn].Value),
            Is.EqualTo(expectedEvents.Where(static value => Type(value) != UaNodeIds.EventQueueOverflowEventType)
                .Select(static value => value.EventFields![IdColumn].Value)));
        Assert.That(actualEvents.Length, Is.LessThanOrEqualTo(capacity + 1));
    }

    /// <summary>未启用时一槽仍交付完整刷新，where筛空也保留首尾标记。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DefaultModeKeepsIndependentMarkers(bool excludeCondition)
    {
        var state = State(1, true, false, excludeCondition);
        var retained = Alarm().SetActive(true).Event;
        state.BeginRefresh(state.PrepareRefresh(new[] { retained }, RefreshBudget));
        Assert.That(state.RefreshSlots, Is.EqualTo(excludeCondition ? 2 : 3));
        Assert.That(Drain(state).Select(Type), Is.EqualTo(excludeCondition
            ? new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }
            : new[] { UaNodeIds.RefreshStartEventType, retained.EventType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>已保留的发布游标遇到刷新修改普通环时，仍只投影原值，提交不误删新序列。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void PreparedCursorSurvivesRefreshMutation(bool shared, bool discardOldest)
    {
        var state = State(SmallCapacity, discardOldest, shared);
        var original = new[] { Event("original-a"), Event("original-b") };
        foreach (var value in original) state.Enqueue(value);
        var cursor = state.PreparePublication();
        var selected = new List<EventFieldList> { state.Preview(cursor, ClientHandle, new()) };
        var retained = Alarm().SetActive(true).Event;
        var prepared = state.PrepareRefresh(new[] { retained }, RefreshBudget);
        state.BeginRefresh(prepared);
        while (cursor.HasNotifications) selected.Add(state.Preview(cursor, ClientHandle, new()));
        state.CommitPublication(selected.Count);
        Assert.That(selected.Select(static value => value.EventFields![IdColumn].Value),
            Is.EqualTo(original.Select(static value => ConditionRefreshQueueTests.Identity(value))));
        var remaining = Drain(state);
        Assert.That(remaining.Select(Type), Is.EqualTo(!shared
            ? new[] { UaNodeIds.RefreshStartEventType, retained.EventType, UaNodeIds.RefreshEndEventType }
            : discardOldest
                ? new[] { UaNodeIds.EventQueueOverflowEventType, retained.EventType, UaNodeIds.RefreshEndEventType }
                : new[] { UaNodeIds.EventQueueOverflowEventType }));
        if (!shared || discardOldest)
            Assert.That(remaining.Single(value => Type(value) == retained.EventType).EventFields![IdColumn].Value,
                Is.EqualTo(ConditionRefreshQueueTests.Identity(retained)));
    }

    /// <summary>保留最旧的环在回调中新添溢出位置，不得使原枚举器失效或删除新标记。</summary>
    [Test]
    public void NewOverflowPositionDoesNotInvalidatePublication()
    {
        var state = State(SmallCapacity, false, true);
        var first = Event("first");
        var second = Event("second");
        var third = Event("third");
        state.Enqueue(first);
        state.Enqueue(second);
        state.Enqueue(Event("dropped-before"));
        Assert.That(state.Take(ClientHandle).EventFields![IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(first)));
        state.Enqueue(third);
        var cursor = state.PreparePublication();
        var selected = new List<EventFieldList> { state.Preview(cursor, ClientHandle, new()) };
        state.Enqueue(Event("dropped-during"));
        while (cursor.HasNotifications) selected.Add(state.Preview(cursor, ClientHandle, new()));
        state.CommitPublication(selected.Count);
        Assert.That(selected.Select(Type), Is.EqualTo(new[] { second.EventType, UaNodeIds.EventQueueOverflowEventType, third.EventType }));
        Assert.That(selected[0].EventFields![IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(second)));
        Assert.That(selected[^1].EventFields![IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(third)));
        Assert.That(Drain(state).Select(Type), Is.EqualTo(new[] { UaNodeIds.EventQueueOverflowEventType }));
    }

    /// <summary>清空后同一事件在相同位置重新入队，旧轮次提交不能以位置巧合误删它。</summary>
    [Test]
    public void ResetDuringPublicationPreservesNewlyQueuedIdentity()
    {
        var state = State(SmallCapacity, true, true);
        var first = Event("first");
        var second = Event("second");
        state.Enqueue(first);
        state.Enqueue(second);
        var cursor = state.PreparePublication();
        var selected = new List<EventFieldList> { state.Preview(cursor, ClientHandle, new()) };
        state.Clear();
        state.Enqueue(first);
        while (cursor.HasNotifications) selected.Add(state.Preview(cursor, ClientHandle, new()));
        state.CommitPublication(selected.Count);
        Assert.That(selected.Select(static value => value.EventFields![IdColumn].Value),
            Is.EqualTo(new[] { ConditionRefreshQueueTests.Identity(first), ConditionRefreshQueueTests.Identity(second) }));
        Assert.That(Drain(state).Single().EventFields![IdColumn].Value, Is.EqualTo(ConditionRefreshQueueTests.Identity(first)));
    }

    /// <summary>发布期间修改淘汰方向可以转换溢出存放位置，提交仍按原标记身份清理一次。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DirectionChangeKeepsOriginalOverflowOwnership(bool discardOldest)
    {
        var state = State(SmallCapacity, discardOldest, true);
        state.Enqueue(Event("first"));
        state.Enqueue(Event("second"));
        state.Enqueue(Event("overflow"));
        var cursor = state.PreparePublication();
        var selected = new List<EventFieldList> { state.Preview(cursor, ClientHandle, new()) };
        state.Configure(new MonitoringParameters
        {
            QueueSize = SmallCapacity,
            DiscardOldest = !discardOldest,
            Filter = UaMessageEncoding.EncodeExtension(CreateFilter())
        },
            new UaSubscriptionOptions { UseEventQueueForConditionRefresh = true });
        while (cursor.HasNotifications) selected.Add(state.Preview(cursor, ClientHandle, new()));
        state.CommitPublication(selected.Count);
        Assert.That(selected.Count(value => Type(value) == UaNodeIds.EventQueueOverflowEventType), Is.EqualTo(1));
        Assert.That(state.HasNotifications, Is.False);
    }

    /// <summary>检查点按保存时的剩余顺序恢复，改用共用模式不能重排旧独立刷新。</summary>
    [TestCase(false, false, 0)]
    [TestCase(false, true, 0)]
    [TestCase(true, false, 0)]
    [TestCase(true, true, 0)]
    [TestCase(false, false, 1)]
    [TestCase(false, true, 1)]
    [TestCase(true, false, 1)]
    [TestCase(true, true, 1)]
    public void CheckpointKeepsSavedModeAndRemainingOrder(bool originalShared, bool restoredShared, int consumed)
    {
        var original = State(SmallCapacity, true, originalShared);
        var retained = Alarm().SetActive(true).Event;
        original.BeginRefresh(original.PrepareRefresh(new[] { retained }, RefreshBudget));
        for (var index = 0; index < consumed; index++) original.Take(ClientHandle);
        var restored = Restore(original, restoredShared);
        AssertEventsEqual(Drain(restored), Drain(original));
    }

    /// <summary>当前v5格式的空刷新槽保留，切换选项恢复不能复活已拒绝的条件正文。</summary>
    [Test]
    public void NullableRefreshSlotsSurviveEnablingSharedModeOnRestore()
    {
        var original = State(SmallCapacity, true, false);
        original.BeginRefresh(original.PrepareRefresh(new[] { Alarm().SetActive(true).Event }, RefreshBudget));
        original.DiscardPublication(new List<int> { 1 });
        Assert.That(original.RefreshSlots, Is.EqualTo(3));
        var restored = Restore(original, true);
        Assert.That(restored.RefreshSlots, Is.EqualTo(3));
        Assert.That(Drain(restored).Select(Type), Is.EqualTo(new[] { UaNodeIds.RefreshStartEventType, UaNodeIds.RefreshEndEventType }));
    }

    /// <summary>恢复只使用现有事件状态读写器，最终读取器必须精确消费全部正文。</summary>
    private UaEventMonitoredItemState Restore(UaEventMonitoredItemState original, bool shared)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        original.WriteCheckpoint(ref writer);
        var restored = State(SmallCapacity, true, shared);
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        restored.ReadCheckpoint(ref reader, RefreshBudget);
        reader.EnsureEnd();
        return restored;
    }

    /// <summary>独立事件项使用真实过滤器编译及服务器模型。</summary>
    private UaEventMonitoredItemState State(uint capacity, bool discardOldest, bool shared, bool exclude = false)
    {
        var state = new UaEventMonitoredItemState(_server.AddressSpace, UaNodeIds.Server, _clock);
        state.Configure(new MonitoringParameters
        {
            QueueSize = capacity,
            DiscardOldest = discardOldest,
            Filter = UaMessageEncoding.EncodeExtension(CreateFilter(exclude))
        },
            new UaSubscriptionOptions { UseEventQueueForConditionRefresh = shared });
        return state;
    }

    /// <summary>标记与普通事件共用完整字段布局，筛空仅在准备条件正文时生效。</summary>
    internal static EventFilter CreateFilter(bool exclude = false) => new()
    {
        SelectClauses = new[] { Field("EventType"), Field("EventId"), Field("SourceNode"), Field("SourceName") },
        WhereClause = exclude ? new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.GreaterThan, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(Field("Severity")),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(UaEvent.MaximumSeverity) })
            }
        } }
        } : null!
    };

    /// <summary>标准协议字段名保持规范定义，与C#成员名称无绑定。</summary>
    private static SimpleAttributeOperand Field(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>事件身份及源由真实不可变事件生成。</summary>
    private UaEvent Event(string name) => new(UaNodeIds.BaseEventType, UaNodeIds.Server, name,
        _clock.GetUtcNow().UtcDateTime, new UaLocalizedText(name), UaEvent.MinimumSeverity);

    /// <summary>真实条件实例提供可恢复的分支和实例身份。</summary>
    private UaCondition Alarm() => _server.Conditions.Create(new UaConditionOptions { NodeId = new("queue-alarm", 1), Name = "queue-alarm" });

    /// <summary>以真实出队顺序读取全部字段，不以队列个数代替正文断言。</summary>
    private static EventFieldList[] Drain(UaEventMonitoredItemState state)
    {
        var values = new List<EventFieldList>();
        while (state.HasNotifications) values.Add(state.Take(ClientHandle));
        return values.ToArray();
    }

    /// <summary>恢复结果按真实协议编码比较类型、完整身份、源和名称，数组字段按内容验证。</summary>
    private static void AssertEventsEqual(EventFieldList[] actual, EventFieldList[] expected)
    {
        Assert.That(UaMessageEncoding.EncodeExtension(new EventNotificationList { Events = actual }).Body,
            Is.EqualTo(UaMessageEncoding.EncodeExtension(new EventNotificationList { Events = expected }).Body));
    }

    /// <summary>直接读取共享布局的类型列。</summary>
    internal static UaNodeId Type(EventFieldList value) => (UaNodeId)value.EventFields![TypeColumn].Value!;

    /// <summary>从既有不可变事件字段读取标准身份，断言持有独占字节副本。</summary>
    internal static byte[] Identity(UaEvent value) => ((byte[])value.Read(UaEvent.FieldKey(
        new[] { new UaQualifiedName(0, "EventId") }, UaAttributeIds.Value)).Value!).AsSpan().ToArray();
}
