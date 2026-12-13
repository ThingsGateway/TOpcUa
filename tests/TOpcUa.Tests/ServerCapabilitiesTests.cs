using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>能力必须公布本实例实际执行的预算，真实会话和订阅越界结果不能与声明脱节。</summary>
public sealed class ServerCapabilitiesTests
{
    /// <summary>非默认容量同时经过标准读取与真实准入，单会话、单订阅和全局上限分别验证。</summary>
    [Test]
    public async Task PublishedCapacityMatchesSessionSubscriptionAndMonitoringAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer
        {
            MaximumSessions = 2,
            SubscriptionOptions = new()
            {
                MaximumSubscriptions = 3,
                MaximumSubscriptionsPerSession = 2,
                MaximumMonitoredItems = 3,
                MaximumMonitoredItemsPerSubscription = 2,
                MaximumQueueSize = 3,
                MinimumInterval = 20
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = new UaClient(); await first.ConnectAsync(endpoint, timeout.Token); await first.OpenSessionAsync(timeout.Token);
        await using var second = new UaClient(); await second.ConnectAsync(endpoint, timeout.Token); await second.OpenSessionAsync(timeout.Token);
        await using var third = new UaClient(); await third.ConnectAsync(endpoint, timeout.Token);
        var refused = await Assert.ThrowsAsync<UaException>(async () => await third.OpenSessionAsync(timeout.Token));
        Assert.That(refused!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySessions));
        var limits = new (UaNodeId Id, uint Value)[] {
            (UaNodeIds.ServerCapabilitiesMaxSessions, 2), (UaNodeIds.ServerCapabilitiesMaxSubscriptions, 3),
            (UaNodeIds.ServerCapabilitiesMaxSubscriptionsPerSession, 2), (UaNodeIds.ServerCapabilitiesMaxMonitoredItems, 3),
            (UaNodeIds.ServerCapabilitiesMaxMonitoredItemsPerSubscription, 2), (UaNodeIds.ServerCapabilitiesMaxMonitoredItemsQueueSize, 3) };
        var read = await first.ReadAsync(new ReadRequest
        {
            NodesToRead = limits.Select(item => new ReadValueId
            {
                NodeId = item.Id,
                AttributeId = UaAttributeIds.Value
            }).ToArray()
        }, timeout.Token);
        for (var index = 0; index < limits.Length; index++)
        {
            Assert.That(read.Results![index].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results[index].Value!.Value.GetUInt32(), Is.EqualTo(limits[index].Value));
        }
        var firstSubscription = await Subscribe(first, timeout.Token);
        var secondSubscription = await Subscribe(first, timeout.Token);
        var perSession = await Assert.ThrowsAsync<UaException>(async () => await Subscribe(first, timeout.Token));
        Assert.That(perSession!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        await Subscribe(second, timeout.Token);
        var global = await Assert.ThrowsAsync<UaException>(async () => await Subscribe(second, timeout.Token));
        Assert.That(global!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManySubscriptions));
        var items = await Monitor(first, firstSubscription, 3, timeout.Token);
        Assert.That(items.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] {
            UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTooManyMonitoredItems }));
        Assert.That(items.Results!.Take(2).Select(item => item.RevisedQueueSize), Is.All.EqualTo(3));
        var remaining = await Monitor(first, secondSubscription, 2, timeout.Token);
        Assert.That(remaining.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTooManyMonitoredItems }));
        Assert.That(remaining.Results![0].RevisedQueueSize, Is.EqualTo(3));
        Assert.That(remaining.Results[0].RevisedSamplingInterval, Is.EqualTo(20));
    }

    /// <summary>编码、服务操作和事件预算都公布真实上界，不虚报未认证的Profile。</summary>
    [Test]
    public async Task EncodingFilterAndOperationLimitsHaveCorrectTypesAndBrowseRelationships()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var operationLimit = (uint)UaServerConnection.MaximumServiceOperations;
        var expected = new (UaNodeId Id, uint Value)[] {
            (UaNodeIds.ServerCapabilitiesMaxArrayLength, (uint)UaEncodingLimits.Default.MaxArrayLength),
            (UaNodeIds.ServerCapabilitiesMaxStringLength, (uint)UaEncodingLimits.Default.MaxByteStringLength),
            (UaNodeIds.ServerCapabilitiesMaxByteStringLength, (uint)UaEncodingLimits.Default.MaxByteStringLength),
            (UaNodeIds.ServerCapabilitiesMaxSelectClauseParameters, UaEvent.MaximumFields),
            (UaNodeIds.ServerCapabilitiesMaxWhereClauseParameters, UaEventFilterPlan.MaximumElements),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerRead, operationLimit),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxMonitoredItemsPerCall, operationLimit) };
        foreach (var item in expected)
        {
            var node = Node(server, item.Id); var value = node.Read(UaAttributeIds.Value);
            Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.UInt32));
            Assert.That(value.Value.Value.GetUInt32(), Is.EqualTo(item.Value));
            Assert.That(node.TypeDefinition, Is.EqualTo(UaNodeIds.PropertyType));
        }
        Assert.That(Node(server, UaNodeIds.ServerCapabilitiesMaxBrowseContinuationPoints).Read(UaAttributeIds.Value).Value!.Value.GetUInt16(),
            Is.EqualTo(UaServerConnection.MaximumBrowseContinuationPoints));
        Assert.That(Node(server, UaNodeIds.ServerCapabilitiesMaxQueryContinuationPoints).Read(UaAttributeIds.Value).Value!.Value.GetUInt16(), Is.Zero);
        Assert.That(Node(server, UaNodeIds.ServerCapabilitiesMaxHistoryContinuationPoints).Read(UaAttributeIds.Value).Value!.Value.GetUInt16(), Is.Zero);
        Assert.That(Node(server, UaNodeIds.ServerCapabilitiesMinSupportedSampleRate).Read(UaAttributeIds.Value).Value!.Value.GetDouble(), Is.EqualTo(10));
        var profiles = Node(server, UaNodeIds.ServerCapabilitiesServerProfileArray);
        Assert.That(profiles.ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
        Assert.That(profiles.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(Array.Empty<string>()));
        var locales = Node(server, UaNodeIds.ServerCapabilitiesLocaleIdArray);
        var first = (string[])locales.Read(UaAttributeIds.Value).Value!.Value.Value!;
        Assert.That(first, Is.EqualTo(new[] { "en-US" })); first[0] = "mutated-response";
        Assert.That(locales.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { "en-US" }));
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var result = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = UaNodeIds.ServerCapabilitiesOperationLimits, BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasProperty, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var properties = result.Results![0].References!;
        Assert.That(properties.Select(item => item.BrowseName.Name), Is.EquivalentTo(new[] { "MaxNodesPerRead", "MaxNodesPerWrite",
            "MaxNodesPerMethodCall", "MaxNodesPerBrowse", "MaxNodesPerRegisterNodes", "MaxNodesPerTranslateBrowsePathsToNodeIds",
            "MaxNodesPerNodeManagement", "MaxMonitoredItemsPerCall", "MaxNodesPerHistoryReadData", "MaxNodesPerHistoryReadEvents",
            "MaxNodesPerHistoryUpdateData", "MaxNodesPerHistoryUpdateEvents" }));
        Assert.That(properties.Select(item => item.TypeDefinition.NodeId), Is.All.EqualTo(UaNodeIds.PropertyType));
        var values = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = properties.Select(item => new ReadValueId
            {
                NodeId = item.NodeId.NodeId,
                AttributeId = UaAttributeIds.Value
            }).ToArray()
        }, timeout.Token);
        Assert.That(values.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(values.Results!.Select(item => item.Value!.Value.GetUInt32()), Is.All.EqualTo(operationLimit));
        Assert.That(Node(server, UaNodeIds.ServerCapabilitiesOperationLimits).TypeDefinition, Is.EqualTo(UaNodeIds.OperationLimitsType));
    }

    /// <summary>实际建立会话拥有的订阅，返回值用于后续监控项准入而非只检查ID存在。</summary>
    private static async Task<uint> Subscribe(UaClient client, CancellationToken cancellationToken)
        => (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken)).SubscriptionId;

    /// <summary>请求超过每项队列上限，修订值必须回到公布的真实预算，并逐项报告总量越界。</summary>
    private static Task<CreateMonitoredItemsResponse> Monitor(UaClient client, uint subscription, int count, CancellationToken cancellationToken)
        => client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            ItemsToCreate = Enumerable.Range(0, count).Select(index => new MonitoredItemCreateRequest
            {
                ItemToMonitor = new()
                {
                    NodeId = UaNodeIds.ServerStatusState,
                    AttributeId = UaAttributeIds.Value
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = (uint)index, SamplingInterval = 1, QueueSize = 100 }
            }).ToArray()
        }, cancellationToken).AsTask();

    /// <summary>不将缺失节点的默认字段解释为合法的零限制。</summary>
    private static UaNode Node(UaServer server, UaNodeId id)
    {
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True); return node!;
    }
}
