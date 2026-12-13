using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 使用真实 Foundation TCP 与生成的四种管理服务验证混合结果、后继操作和监控生命周期。
/// </summary>
public sealed class NodeManagementTransportTests
{
    /// <summary>四种服务的逐项错误不会吞掉同批成功，创建的值能真实读写和浏览，删除后拒绝旧身份。</summary>
    [Test]
    public async Task NodeManagementServicesPreservePartialResultsAndRecover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var folder = new UaNodeId("managed-folder", 1);
        var variable = new UaNodeId("managed-variable", 1);
        var created = await client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[]
        {
            NodeManagementTests.Node("managed-folder", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new ObjectAttributes()),
            NodeManagementTests.Node("invalid-parent", NodeClass.Object, new UaNodeId("absent", 1), UaNodeIds.Organizes, new ObjectAttributes()),
            NodeManagementTests.Node("managed-variable", NodeClass.Variable, folder, UaNodeIds.HasComponent, Variable(7))
        }
        }, timeout.Token);
        Assert.That(created.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadParentNodeIdInvalid, UaStatusCodes.Good }));
        Assert.That(created.Results!.Select(item => item.AddedNodeId), Is.EqualTo(new[] { folder, default(UaNodeId), variable }));
        var references = await client.AddReferencesAsync(new AddReferencesRequest
        {
            ReferencesToAdd = new[]
        {
            new AddReferencesItem { SourceNodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(variable), TargetNodeClass = NodeClass.Variable },
            new AddReferencesItem { SourceNodeId = folder, ReferenceTypeId = UaNodeIds.HasComponent, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(variable) },
            new AddReferencesItem { SourceNodeId = new UaNodeId("absent", 1), ReferenceTypeId = UaNodeIds.HasComponent, IsForward = true,
                TargetNodeId = new UaExpandedNodeId(variable) }
        }
        }, timeout.Token);
        Assert.That(references.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadDuplicateReferenceNotAllowed, UaStatusCodes.BadSourceNodeIdInvalid }));
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.String, "wrong")) },
            new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(42)) }
        }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.DataType }
        },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, timeout.Token);
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(read.Results![0].Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(read.Results[1].Value!.Value.Value, Is.EqualTo(UaNodeIds.Int32));
        var removed = await client.DeleteReferencesAsync(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[]
        {
            new DeleteReferencesItem { SourceNodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true, TargetNodeId = new UaExpandedNodeId(variable), DeleteBidirectional = true },
            new DeleteReferencesItem { SourceNodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true, TargetNodeId = new UaExpandedNodeId(variable), DeleteBidirectional = true }
        }
        }, timeout.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.UncertainReferenceNotDeleted }));
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
        {
            new BrowseDescription { NodeId = variable, BrowseDirection = BrowseDirection.Inverse,
                ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.All }
        }
        }, timeout.Token);
        Assert.That(browsed.Results![0].References!.Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { folder }));
        var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
        {
            new DeleteNodesItem { NodeId = variable, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = variable, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = UaNodeIds.Server, DeleteTargetReferences = true }
        }
        }, timeout.Token);
        Assert.That(deleted.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadNoDeleteRights }));
        read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value }
        },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, timeout.Token);
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.Good }));
        Assert.That(read.Results![1].Value!.Value.GetInt32(), Is.Zero);
    }

    /// <summary>删除后立即复用相同节点标识，旧监控项仍报告旧实例已删除，正常读请求使用新实例。</summary>
    [Test]
    public async Task DeletedMonitoredNodesDoNotFollowReusedIdentifiers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var variable = new UaNodeId("reused-variable", 1);
        var created = await client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[]
        {
            NodeManagementTests.Node("reused-variable", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Variable(7))
        }
        }, timeout.Token);
        Assert.That(created.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var items = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters { ClientHandle = 71, SamplingInterval = 20, QueueSize = 4, DiscardOldest = true }
            } }
        }, timeout.Token);
        Assert.That(items.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var first = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var initial = (DataChangeNotification)UaMessageEncoding.DecodeExtension(first.NotificationMessage.NotificationData!.Single())!;
        Assert.That(initial.MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That((await client.DeleteNodesAsync(new DeleteNodesRequest
        {
            NodesToDelete = new[]
        {
            new DeleteNodesItem { NodeId = variable, DeleteTargetReferences = true }
        }
        }, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[]
        {
            NodeManagementTests.Node("reused-variable", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Variable(100))
        }
        }, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var next = await client.PublishAsync(new PublishRequest(), timeout.Token);
        var changed = ((DataChangeNotification)UaMessageEncoding.DecodeExtension(next.NotificationMessage.NotificationData!.Single())!).MonitoredItems!.Single();
        Assert.That(changed.ClientHandle, Is.EqualTo(71));
        Assert.That(changed.Value.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(changed.Value.Value, Is.Null);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value }
        },
            TimestampsToReturn = TimestampsToReturn.Neither
        }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(100));
        Assert.That((await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, timeout.Token)).Results,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
    }

    /// <summary>协议初值和声明固定为可读写 Int32 标量，后继类型拒绝有独立业务预期。</summary>
    private static VariableAttributes Variable(int value)
    {
        return new VariableAttributes
        {
            SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank
            | NodeAttributesMask.Value | NodeAttributesMask.AccessLevel),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.Scalar,
            Value = UaVariant.FromInt32(value),
            AccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite)
        };
    }
}
