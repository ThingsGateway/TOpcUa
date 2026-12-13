using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准告警汇总通过真实条件、分支、过滤和地址空间事务验证，不以节点存在代替状态行为。</summary>
public sealed class AlarmSummaryTests
{
    /// <summary>相同最高严重程度分别退出，降级和全部完成均应准确移除旧索引，重复报告不能重复计数。</summary>
    [Test]
    public async Task SeverityIndexesPreserveEqualPeaksAndReturnToAnEmptySummary()
    {
        await using var server = new UaServer();
        var summary = Summary(server);
        Check(summary, 0, 0, 0, 0, 0);
        var low = Alarm(server, "low", 300);
        var high = Alarm(server, "high", 900);
        var equal = Alarm(server, "equal", 900);
        low.SetActive(true);
        high.SetActive(true);
        equal.SetActive(true);
        equal.SetActive(true);
        Check(summary, 3, 3, 0, 900, 900);
        high.SetActive(false);
        await Acknowledge(server, high, high.Current);
        Check(summary, 2, 2, 0, 900, 900);
        equal.SetActive(true, severity: 700);
        Check(summary, 2, 2, 0, 700, 700);
        equal.SetActive(false);
        Check(summary, 1, 2, 0, 300, 700);
        await Acknowledge(server, equal, equal.Current);
        low.SetActive(false);
        await Acknowledge(server, low, low.Current);
        Check(summary, 0, 0, 0, 0, 0);
        low.SetActive(true);
        Check(summary, 1, 1, 0, 300, 300);
    }

    /// <summary>重新激活保留旧代次未完成动作，确认与复核各自退出，历史活动位不能增加当前活动计数。</summary>
    [Test]
    public async Task HistoricalAcknowledgementAndConfirmationRemainIndependentOfTheCurrentBranch()
    {
        await using var server = new UaServer();
        var alarm = Alarm(server, "branched", 850, confirmation: true);
        var first = alarm.SetActive(true);
        alarm.SetActive(false);
        alarm.SetActive(true, severity: 400);
        var summary = Summary(server);
        Check(summary, 1, 2, 2, 400, 850);
        await Acknowledge(server, alarm, first);
        Check(summary, 1, 1, 2, 400, 400);
        await Acknowledge(server, alarm, first, confirm: true);
        Check(summary, 1, 1, 1, 400, 400);
        await Acknowledge(server, alarm, alarm.Current);
        Check(summary, 1, 0, 1, 400, 0);
        await Acknowledge(server, alarm, alarm.Current, confirm: true);
        Check(summary, 1, 0, 0, 400, 0);
        alarm.SetActive(false);
        Check(summary, 0, 0, 0, 0, 0);
    }

    /// <summary>普通可确认条件及禁用告警不参与；重新启用恢复尚待处理的全部分支，删除释放其贡献。</summary>
    [Test]
    public async Task DisabledAndNonAlarmConditionsAreExcludedWithoutLosingPendingBranches()
    {
        await using var server = new UaServer();
        var summary = Summary(server);
        var plain = server.Conditions.Create(new UaConditionOptions { NodeId = new("plain", 1), Name = "plain", EventType = UaNodeIds.AcknowledgeableConditionType });
        plain.SetRetained(true);
        Check(summary, 0, 0, 0, 0, 0);
        var alarm = Alarm(server, "enabled", 600, confirmation: true);
        alarm.SetActive(true);
        alarm.SetActive(false);
        alarm.SetActive(true);
        Check(summary, 1, 2, 2, 600, 600);
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.ConditionTypeDisable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Check(summary, 0, 0, 0, 0, 0);
        Assert.That((await AlarmTypeTestModel.Call(server, alarm, UaNodeIds.ConditionTypeEnable)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Check(summary, 1, 2, 2, 600, 600);
        Assert.That(server.Conditions.Remove(alarm.NodeId), Is.True);
        Check(summary, 0, 0, 0, 0, 0);
        var replacement = Alarm(server, "enabled", 250);
        replacement.SetActive(true);
        Check(summary, 1, 1, 0, 250, 250);
    }

    /// <summary>对象和变量均可作为汇总父来源，层级引用的环、多路径及动态撤销只改变范围，不重复纳入告警。</summary>
    [TestCase(false, TestName = "AlarmSummaryScope_ObjectParent")]
    [TestCase(true, TestName = "AlarmSummaryScope_VariableParent")]
    public async Task HierarchicalScopeDeduplicatesCyclesAndRebuildsAfterReferenceChanges(bool variable)
    {
        await using var server = new UaServer();
        var parent = Source(server, "parent", variable);
        var child = Source(server, "child", true);
        var intermediate = Source(server, "intermediate");
        var outside = Source(server, "outside");
        var edge = new UaModelReference(parent.NodeId, UaNodeIds.HasComponent, child.NodeId);
        var alternative = new UaModelReference(intermediate.NodeId, UaNodeIds.HasComponent, child.NodeId);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { edge, alternative,
            new UaModelReference(parent.NodeId, UaNodeIds.HasComponent, intermediate.NodeId),
            new UaModelReference(child.NodeId, UaNodeIds.HasComponent, parent.NodeId) }));
        var local = Summary(server, parent.NodeId);
        var all = Summary(server, name: "all");
        Alarm(server, "at-parent", 350, parent.NodeId).SetActive(true);
        var inside = Alarm(server, "at-child", 800, child.NodeId);
        inside.SetActive(true);
        Alarm(server, "at-outside", 950, outside.NodeId).SetActive(true);
        Check(local, 2, 2, 0, 800, 800);
        Check(all, 3, 3, 0, 950, 950);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { edge }));
        Check(local, 2, 2, 0, 800, 800);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { alternative }));
        Check(local, 1, 1, 0, 350, 350);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { edge }));
        Check(local, 2, 2, 0, 800, 800);
        server.AddressSpace.RemoveOwnedNodes(new[] { child });
        Check(local, 1, 1, 0, 350, 350);
        Check(all, 2, 2, 0, 950, 950);
        Assert.That(Assert.Throws<UaException>(() => inside.SetActive(false))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Check(local, 1, 1, 0, 350, 350);
    }

    /// <summary>直接引用写入只推进结构戳，读取与下一次报告仍须纳入此前已经活动的来源。</summary>
    [TestCase(false, TestName = "AlarmSummaryDirectReference_HostRead")]
    [TestCase(true, TestName = "AlarmSummaryDirectReference_NodeRead")]
    public async Task DirectReferenceChangesRefreshExistingBranchesBeforeTheNextRead(bool nodeRead)
    {
        await using var server = new UaServer();
        var parent = Source(server, "direct-parent");
        var child = Source(server, "direct-child");
        var summary = Summary(server, parent.NodeId);
        var alarm = Alarm(server, "direct-child-alarm", 800, child.NodeId);
        alarm.SetActive(true);
        Check(summary, 0, 0, 0, 0, 0);
        var version = server.AddressSpace.ModelVersion;
        server.AddressSpace.AddReference(parent.NodeId, UaNodeIds.HasComponent, child.NodeId);
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        if (nodeRead) Assert.That(Read(server, summary, "ActiveCount").GetUInt32(), Is.EqualTo(1u));
        Check(summary, 1, 1, 0, 800, 800);
        alarm.SetActive(true, severity: 650);
        Check(summary, 1, 1, 0, 650, 650);
    }

    /// <summary>无关告警先触发增量报告时也须刷新全部旧分支，不能只修正当前报告的贡献。</summary>
    [Test]
    public async Task DirectReferenceChangesRefreshAllBranchesBeforeAnUnrelatedReport()
    {
        await using var server = new UaServer();
        var parent = Source(server, "direct-report-parent");
        var child = Source(server, "direct-report-child");
        var summary = Summary(server, parent.NodeId);
        var inside = Alarm(server, "direct-report-alarm", 700, child.NodeId);
        var outside = Alarm(server, "direct-report-outside", 900);
        inside.SetActive(true);
        Check(summary, 0, 0, 0, 0, 0);
        server.AddressSpace.AddReference(parent.NodeId, UaNodeIds.HasComponent, child.NodeId);
        outside.SetActive(true);
        Check(summary, 1, 1, 0, 700, 700);
    }

    /// <summary>直接引用变化与节点读取并行时只能发布完整汇总，最后一次读取必须包含全部既有活动分支。</summary>
    [Test]
    public async Task ConcurrentDirectReferencesAndReadsKeepTheFinalSummary()
    {
        const int count = 16;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var parent = Source(server, "parallel-summary-parent");
        var sources = new UaNode[count];
        for (var index = 0; index < count; index++)
        {
            sources[index] = Source(server, "parallel-summary-source-" + index);
            Alarm(server, "parallel-summary-alarm-" + index, 700, sources[index].NodeId).SetActive(true);
        }
        var summary = Summary(server, parent.NodeId);
        var fieldId = AlarmTypeTestModel.Resolve(server, summary.NodeId, "ActiveCount");
        Assert.That(server.AddressSpace.TryGetNode(fieldId, out var field), Is.True);
        Check(summary, 0, 0, 0, 0, 0);
        using var ready = new Barrier(2);
        var updates = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            foreach (var source in sources)
                server.AddressSpace.AddReference(parent.NodeId, UaNodeIds.HasComponent, source.NodeId);
        }, timeout.Token);
        var reads = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            for (var index = 0; index < count * 4; index++)
            {
                var value = field!.Read(UaAttributeIds.Value);
                Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(value.Value!.Value.GetUInt32(), Is.InRange(0u, (uint)count));
            }
        }, timeout.Token);
        await Task.WhenAll(updates, reads).WaitAsync(timeout.Token);
        Assert.That(field!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo((uint)count));
        Check(summary, count, count, 0, 700, 700);
    }

    /// <summary>严重程度边界和类型过滤复用真实最新事件，空或null过滤均恢复全量，安装前已活动的告警也进入基线。</summary>
    [Test]
    public async Task FiltersFollowLatestEventsAndCanBeReplacedByEmptyOrNullFilters()
    {
        await using var server = new UaServer();
        var low = Alarm(server, "filtered-low", 699);
        var high = Alarm(server, "filtered-high", 700);
        low.SetActive(true);
        high.SetActive(true);
        var summary = Summary(server, filter: SeverityFilter(700));
        Check(summary, 1, 1, 0, 700, 700);
        low.SetActive(true, severity: 701);
        Check(summary, 2, 2, 0, 701, 701);
        high.SetActive(true, severity: 699);
        Check(summary, 1, 1, 0, 701, 701);
        summary.UpdateFilter(new ContentFilter
        {
            Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
            FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, UaNodeIds.CertificateExpirationAlarmType) }) } } }
        });
        Check(summary, 0, 0, 0, 0, 0);
        summary.UpdateFilter(new ContentFilter());
        Check(summary, 2, 2, 0, 701, 701);
        summary.UpdateFilter(null);
        Check(summary, 2, 2, 0, 701, 701);
        Assert.That(Read(server, summary, "Filter").Value, Is.EqualTo(default(UaExtensionObject)));
    }

    /// <summary>过滤确认状态必须读取该历史分支的最新事件，旧事件和当前分支都不能替代确认结果。</summary>
    [Test]
    public async Task HistoricalFilterEvaluationUsesTheAcknowledgedBranchEvent()
    {
        await using var server = new UaServer();
        var alarm = Alarm(server, "history-filter", 800, confirmation: true);
        var first = alarm.SetActive(true);
        alarm.SetActive(false);
        alarm.SetActive(true, severity: 400);
        var summary = Summary(server, filter: new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.Equals, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.AcknowledgeableConditionType,
                    AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "AckedState"), new UaQualifiedName(0, "Id") } }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromBoolean(false) })
            }
        } }
        });
        Check(summary, 1, 2, 2, 400, 800);
        await Acknowledge(server, alarm, first);
        Check(summary, 1, 1, 1, 400, 400);
        summary.UpdateFilter(null);
        Check(summary, 1, 1, 2, 400, 400);
    }

    /// <summary>外部输入、读回的扩展正文及已失败更新不能修改生效过滤计划或统计，后继合法更新仍正常。</summary>
    [Test]
    public async Task FilterOwnershipAndInvalidUpdatesPreserveTheCommittedSummary()
    {
        await using var server = new UaServer();
        var filter = SeverityFilter(700);
        var summary = Summary(server, filter: filter);
        var alarm = Alarm(server, "owned-filter", 650);
        var original = UaMessageEncoding.EncodeExtension(filter).Body!.ToArray();
        Array.Fill(filter.Elements![0].FilterOperands![1].Body!, byte.MaxValue);
        var returned = (UaExtensionObject)Read(server, summary, "Filter").Value!;
        Assert.That(returned.Body, Is.EqualTo(original));
        Array.Fill(returned.Body!, byte.MaxValue);
        alarm.SetActive(true);
        Check(summary, 0, 0, 0, 0, 0);
        Assert.That(((UaExtensionObject)Read(server, summary, "Filter").Value!).Body, Is.EqualTo(original));
        var invalid = new ContentFilter { Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.GreaterThan } } };
        Assert.Throws<UaException>(() => summary.UpdateFilter(invalid));
        Check(summary, 0, 0, 0, 0, 0);
        Assert.That(((UaExtensionObject)Read(server, summary, "Filter").Value!).Body, Is.EqualTo(original));
        Assert.Throws<UaException>(() => Summary(server, name: "invalid-filter", filter: invalid));
        Assert.That(server.AddressSpace.TryGetNode(new UaNodeId("invalid-filter", 1), out _), Is.False);
        alarm.SetActive(true, severity: 700);
        Check(summary, 1, 1, 0, 700, 700);
        summary.UpdateFilter(SeverityFilter(701));
        Check(summary, 0, 0, 0, 0, 0);
    }

    /// <summary>容量在卸载和原根替换后立即归还，旧句柄不能修改或删除同编号新对象。</summary>
    [Test]
    public async Task RemovalAndRootReplacementRetireOldHandlesAndReleaseCapacity()
    {
        await using var server = new UaServer { MaximumAlarmSummaries = 1 };
        var first = Summary(server);
        Assert.That(Assert.Throws<UaException>(() => Summary(server, name: "over-capacity"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        first.Remove();
        var second = Summary(server);
        Assert.That(Assert.Throws<UaException>(() => first.UpdateFilter(null))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => first.Remove())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var oldField = AlarmTypeTestModel.Resolve(server, second.NodeId, "ActiveCount");
        server.AddressSpace.TryGetNode(oldField, out var field);
        var replacement = new UaNode(second.NodeId, NodeClass.Object, new UaQualifiedName(1, "replacement"), default);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { replacement }, removedNodes: new[] { second.NodeId }));
        Assert.That(field!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => second.Remove())!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(server.AddressSpace.TryGetNode(second.NodeId, out var actual) && ReferenceEquals(actual, replacement), Is.True);
        var next = Summary(server, name: "next");
        Alarm(server, "next-alarm", 450).SetActive(true);
        Check(next, 1, 1, 0, 450, 450);
    }

    /// <summary>父节点删除或替代都会永久退役原汇总，新的父节点不会接管旧节点的动态读取。</summary>
    [TestCase(false, TestName = "AlarmSummaryParent_Deleted")]
    [TestCase(true, TestName = "AlarmSummaryParent_Replaced")]
    public async Task ParentRemovalOrReplacementInvalidatesAllOriginalReads(bool replace)
    {
        await using var server = new UaServer { MaximumAlarmSummaries = 1 };
        var parent = Source(server, "owned-parent");
        var summary = Summary(server, parent.NodeId);
        server.AddressSpace.TryGetNode(summary.NodeId, out var root);
        var replacement = new UaNode(parent.NodeId, NodeClass.Variable, new UaQualifiedName(1, "new-parent"), default, UaNodeIds.Double);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(replace ? new[] { replacement } : null, new[] { parent.NodeId }));
        Assert.That(root!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Assert.Throws<UaException>(() => summary.UpdateFilter(null))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var next = Summary(server, name: "after-parent-removal");
        Alarm(server, "after-parent", 500).SetActive(true);
        Check(next, 1, 1, 0, 500, 500);
    }

    /// <summary>非法业务身份及父节点在安装之前拒绝，不留下可浏览的半份汇总；正常后继仍可使用。</summary>
    [TestCase(0, TestName = "AlarmSummaryConfig_StandardIdentity")]
    [TestCase(1, TestName = "AlarmSummaryConfig_EmptyName")]
    [TestCase(2, TestName = "AlarmSummaryConfig_MissingParent")]
    [TestCase(3, TestName = "AlarmSummaryConfig_TypeParent")]
    public async Task InvalidConfigurationLeavesNoPartialModel(int invalid)
    {
        await using var server = new UaServer();
        var options = new UaAlarmSummaryOptions
        {
            NodeId = invalid == 0 ? UaNodeIds.AlarmStateVariableType : new UaNodeId("invalid-summary", 1),
            Name = invalid == 1 ? " " : "invalid-summary",
            ParentId = invalid switch
            { 2 => new UaNodeId("missing", 1), 3 => UaNodeIds.BaseObjectType, _ => UaNodeIds.Server }
        };
        if (invalid < 2) Assert.Throws<ArgumentException>(() => server.Conditions.CreateSummary(options));
        else Assert.That(Assert.Throws<UaException>(() => server.Conditions.CreateSummary(options))!.StatusCode, Is.EqualTo(UaStatusCodes.BadParentNodeIdInvalid));
        if (invalid != 0) Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var summary = Summary(server);
        Alarm(server, "valid-after-invalid", 500).SetActive(true);
        Check(summary, 1, 1, 0, 500, 500);
    }

    /// <summary>零预算只禁用汇总，负预算拒绝目录初始化；停机后宿主和旧动态变量都明确失败。</summary>
    [Test]
    public async Task DisabledCapacityAndStoppedManagersRejectNewSummaryOperations()
    {
        await using (var disabled = new UaServer { MaximumAlarmSummaries = 0 })
        {
            Assert.That(Assert.Throws<UaException>(() => Summary(disabled))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
            Assert.That(Alarm(disabled, "without-summary", 500).SetActive(true).Active, Is.True);
        }
        await using (var invalid = new UaServer { MaximumAlarmSummaries = -1 }) Assert.Throws<ArgumentOutOfRangeException>(() => Summary(invalid));
        await using var server = new UaServer();
        var summary = Summary(server);
        server.AddressSpace.TryGetNode(summary.NodeId, out var root);
        await server.DisposeAsync();
        Assert.That(Assert.Throws<UaException>(() => summary.UpdateFilter(null))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(root!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>模型事务与告警更新并发时共享同一写入序，过滤重建不会遗漏最后状态或形成反向锁等待。</summary>
    [Test]
    public async Task ConcurrentModelAndConditionUpdatesPreserveTheFinalSummary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var summary = Summary(server);
        var alarm = Alarm(server, "concurrent", 500);
        using var ready = new Barrier(2);
        var models = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            for (var index = 0; index < 16; index++)
            {
                var source = Source(server, "parallel-" + index);
                server.AddressSpace.RemoveOwnedNodes(new[] { source });
            }
        }, timeout.Token);
        var changes = Task.Run(() =>
        {
            ready.SignalAndWait(timeout.Token);
            for (var index = 0; index < 16; index++) { alarm.SetActive(true); alarm.SetActive(false); }
            alarm.SetActive(true, severity: 750);
        }, timeout.Token);
        await Task.WhenAll(models, changes).WaitAsync(timeout.Token);
        Check(summary, 1, 17, 0, 750, 750);
        server.Conditions.Remove(alarm.NodeId);
        Check(summary, 0, 0, 0, 0, 0);
        Alarm(server, "after-concurrent", 600).SetActive(true);
        Check(summary, 1, 1, 0, 600, 600);
    }

    /// <summary>每次比较整份统计及掩码，避免只检查某个计数而遗漏其余索引失配。</summary>
    private static void Check(UaAlarmSummary summary, uint active, uint unack, uint unconfirmed, ushort activeSeverity, ushort unackSeverity)
    {
        var state = (active == 0 ? default : AlarmMask.Active) | (unack == 0 ? default : AlarmMask.Unacknowledged)
            | (unconfirmed == 0 ? default : AlarmMask.Unconfirmed);
        Assert.That(summary.Current, Is.EqualTo(new UaAlarmSummarySnapshot(state, activeSeverity, unackSeverity, active, unack, unconfirmed)));
    }

    /// <summary>测试使用真实标准告警，来源及复核策略显式属于该实例。</summary>
    private static UaCondition Alarm(UaServer server, string name, ushort severity, UaNodeId source = default, bool confirmation = false)
        => server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new(name, 1),
            Name = name,
            Severity = severity,
            SourceNode = source.IsNull ? UaNodeIds.Server : source,
            RequiresConfirmation = confirmation
        });

    /// <summary>默认Server汇总与局部来源共用正式安装入口。</summary>
    private static UaAlarmSummary Summary(UaServer server, UaNodeId parent = default, string name = "summary", ContentFilter? filter = null)
        => server.Conditions.CreateSummary(new UaAlarmSummaryOptions
        {
            NodeId = new(name, 1),
            Name = name,
            ParentId = parent.IsNull ? UaNodeIds.Server : parent,
            Filter = filter
        });

    /// <summary>来源节点通过真实事务发布，变量父节点使用明确的标量数据类型。</summary>
    private static UaNode Source(UaServer server, string name, bool variable = false)
    {
        var node = new UaNode(new UaNodeId(name, 1), variable ? NodeClass.Variable : NodeClass.Object, new UaQualifiedName(1, name), default,
            variable ? UaNodeIds.Double : default);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { node }));
        return node;
    }

    /// <summary>确认输入使用原事件的独占身份，不通过内部状态设置跳过标准方法验证。</summary>
    private static async Task Acknowledge(UaServer server, UaCondition alarm, UaConditionSnapshot snapshot, bool confirm = false)
        => Assert.That((await AlarmTypeTestModel.Call(server, alarm,
            confirm ? UaNodeIds.AcknowledgeableConditionTypeConfirm : UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
            new UaVariant(UaBuiltInType.ByteString, snapshot.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)))).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));

    /// <summary>筛选阈值使用UInt16正文，与真实Severity字段保持同一协议类型。</summary>
    private static ContentFilter SeverityFilter(ushort minimum) => new()
    {
        Elements = new[] { new ContentFilterElement
    {
        FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
        {
            UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType, AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }),
            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(minimum) })
        }
    } }
    };

    /// <summary>读取从真实浏览关系解析字段，失败状态不能被默认正文掩盖。</summary>
    private static UaVariant Read(UaServer server, UaAlarmSummary summary, string name)
    {
        server.AddressSpace.TryGetNode(AlarmTypeTestModel.Resolve(server, summary.NodeId, name), out var node);
        var value = node!.Read(UaAttributeIds.Value);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return value.Value!.Value;
    }
}
