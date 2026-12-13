using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>新增诊断类型和语义分类必须经过真实实例、过滤及TCP标准读取，延时元数据不冒充宿主采集策略。</summary>
public sealed class AlarmDerivedTypeTests
{
    /// <summary>同一派生类型分别经过分类全表，报告名称只使用稳定的业务标签。</summary>
    private static IEnumerable<TestCaseData> DiagnosticTypes()
    {
        yield return new TestCaseData(UaNodeIds.SystemOffNormalAlarmType).SetName("AlarmDerived_SystemOffNormal");
        yield return new TestCaseData(UaNodeIds.InstrumentDiagnosticAlarmType).SetName("AlarmDerived_InstrumentDiagnostic");
        yield return new TestCaseData(UaNodeIds.SystemDiagnosticAlarmType).SetName("AlarmDerived_SystemDiagnostic");
    }

    /// <summary>类型筛选通过真实层级、分类筛选读取真实事件字段，全部新分类都允许作为条件语义而不能直接实例化。</summary>
    [TestCaseSource(nameof(DiagnosticTypes))]
    public async Task DiagnosticInstancesAndEveryClassificationWorkWithTheRealEventFilter(UaNodeId type)
    {
        await using var server = new UaServer();
        var classes = new[] { UaNodeIds.MaintenanceConditionClassType, UaNodeIds.SystemConditionClassType, UaNodeIds.SafetyConditionClassType,
            UaNodeIds.HighlyManagedAlarmConditionClassType, UaNodeIds.TrainingConditionClassType, UaNodeIds.StatisticalConditionClassType,
            UaNodeIds.TestingConditionClassType, UaNodeIds.ProcessConditionClassType };
        foreach (var classification in classes)
        {
            var name = "diagnostic-" + classification;
            var condition = server.Conditions.Create(new UaConditionOptions
            {
                NodeId = new(name, 1),
                Name = name,
                EventType = type,
                ConditionClassId = classification,
                ConditionClassName = new UaLocalizedText("diagnostic category")
            });
            var active = condition.SetActive(true);
            var plan = new UaEventFilterPlan(new EventFilter
            {
                SelectClauses = new[] { Field("ConditionClassId"), Field("ConditionClassName"), Field("ActiveState", "Id") },
                WhereClause = new ContentFilter
                {
                    Elements = new[] { new ContentFilterElement { FilterOperator = FilterOperator.OfType,
                    FilterOperands = new[] { UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = new UaVariant(UaBuiltInType.NodeId, type) }) } } }
                }
            }, server.AddressSpace);
            Assert.That(plan.Status, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(plan.Matches(active.Event), Is.True);
            var selected = plan.Select(active.Event);
            Assert.That(selected[0].Value, Is.EqualTo(classification));
            Assert.That(selected[1].Value, Is.EqualTo(new UaLocalizedText("diagnostic category")));
            Assert.That(selected[2].GetBoolean(), Is.True);
            Assert.That(server.AddressSpace.TryGetNode(classification, out var node), Is.True);
            Assert.That(node!.IsAbstract, Is.True);
            Assert.That(AlarmTypeTestModel.Read(server, condition, "ConditionClassId").Value, Is.EqualTo(classification));
        }
    }

    /// <summary>声音别名、嵌套来源和延时配置真正通过Binary Read；SetActive只提交宿主已评估的状态，不在驱动内暗启计时器。</summary>
    [Test]
    public async Task AudioAliasAndDelayMetadataRoundTripOverTcpWhileActivationRemainsHostDriven()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var server = new UaServer();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("audio-tcp", 1),
            Name = "audio-tcp",
            OnDelay = TimeSpan.FromMilliseconds(1250),
            OffDelay = TimeSpan.FromMilliseconds(2500),
            AudibleSound = new UaAlarmSound { Data = new byte[] { 1, 3, 5 }, ListId = "alerts", AgencyId = "plant", VersionId = "v1" }
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(condition.SetActive(true).Active, Is.True);
        var paths = new[] { new[] { "AudibleSound" }, new[] { "AudibleSound", "ListId" }, new[] { "AudibleSound", "AgencyId" },
            new[] { "AudibleSound", "VersionId" }, new[] { "OnDelay" }, new[] { "OffDelay" }, new[] { "ActiveState", "Id" } };
        var response = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = paths.Select(path => new ReadValueId { NodeId = AlarmTypeTestModel.Resolve(server, condition.NodeId, path), AttributeId = UaAttributeIds.Value }).ToArray()
        }, timeout.Token);
        var values = response.Results!;
        Assert.That(values.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(values[0].Value!.Value.Type, Is.EqualTo(UaBuiltInType.ByteString));
        Assert.That(values[0].Value!.Value.Value, Is.EqualTo(new byte[] { 1, 3, 5 }));
        Assert.That(values.Skip(1).Take(3).Select(value => value.Value!.Value.Value), Is.EqualTo(new[] { "alerts", "plant", "v1" }));
        Assert.That(values[4].Value!.Value.GetDouble(), Is.EqualTo(1250));
        Assert.That(values[5].Value!.Value.GetDouble(), Is.EqualTo(2500));
        Assert.That(values[6].Value!.Value.GetBoolean(), Is.True);
        Assert.That(condition.SetActive(false).Active, Is.False);
    }

    /// <summary>负数或超出一年预算的延时配置在建立节点之前拒绝，不吞掉非法配置后生成默认值。</summary>
    [TestCase(false, -1, TestName = "AlarmDelay_NegativeOnDelay")]
    [TestCase(true, -1, TestName = "AlarmDelay_NegativeOffDelay")]
    [TestCase(false, 366, TestName = "AlarmDelay_ExcessiveOnDelay")]
    [TestCase(true, 366, TestName = "AlarmDelay_ExcessiveOffDelay")]
    public async Task InvalidDelayConfigurationDoesNotInstallAnInstance(bool off, int days)
    {
        await using var server = new UaServer();
        var options = new UaConditionOptions
        {
            NodeId = new("delay-invalid", 1),
            Name = "delay-invalid",
            OnDelay = off ? TimeSpan.Zero : TimeSpan.FromDays(days),
            OffDelay = off ? TimeSpan.FromDays(days) : TimeSpan.Zero
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Conditions.Create(options));
        Assert.That(server.AddressSpace.TryGetNode(options.NodeId, out _), Is.False);
        var condition = server.Conditions.Create(options with { OnDelay = TimeSpan.FromDays(365), OffDelay = TimeSpan.Zero });
        Assert.That(condition.SetActive(true).Active, Is.True);
        Assert.That(AlarmTypeTestModel.Read(server, condition, "OnDelay").GetDouble(), Is.EqualTo(TimeSpan.FromDays(365).TotalMilliseconds));
    }

    /// <summary>条件标准字段保持各自的完整限定路径，嵌套Id不能被根字段替代。</summary>
    private static SimpleAttributeOperand Field(params string[] path) => new()
    {
        TypeDefinitionId = UaNodeIds.AlarmConditionType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = path.Select(name => new UaQualifiedName(0, name)).ToArray()
    };
}
