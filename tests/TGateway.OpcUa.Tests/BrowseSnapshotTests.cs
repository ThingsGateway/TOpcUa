using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>真实TCP分页保持首次字段与当前目标授权，宽节点首包不建立所有协议对象。</summary>
[NonParallelizable]
public sealed class BrowseSnapshotTests
{
    /// <summary>固定业务根仅包含本夹具显式添加的关系。</summary>
    private static readonly UaNodeId Root = new("snapshot-root", 1);

    /// <summary>后页保存旧名称和类型字段，目标实例替换只影响存在性和当前权限，不改写字段。</summary>
    [Test]
    public async Task LaterPagesKeepCapturedFieldsAfterRenameAndTargetReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        Install(server.AddressSpace, 3);
        var expected = server.AddressSpace.Browse(Description(UaBrowseResultMasks.All));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var first = (await client.BrowseAsync(Request(UaBrowseResultMasks.All), timeout.Token)).Results!.Single();
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue { NodeId = Id(1), AttributeId = UaAttributeIds.BrowseName,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Changed"))) },
            DateTime.UtcNow, null), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue { NodeId = Id(1), AttributeId = UaAttributeIds.DisplayName,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Changed display"))) },
            DateTime.UtcNow, null), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = Id(2), DeleteTargetReferences = true }),
            Is.EqualTo(UaStatusCodes.Good));
        server.AddressSpace.AddNode(new UaNode(Id(2), NodeClass.Variable, new(1, "Replacement"), new("Replacement"),
            UaNodeIds.Int32, new(UaVariant.FromInt32(12)), typeDefinition: UaNodeIds.BaseDataVariableType));
        var second = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        AssertFields(second.References!.Single(), expected[1]);
        var third = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { second.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        AssertFields(third.References!.Single(), expected[2]);
        Assert.That(third.ContinuationPoint, Is.Null);
        Assert.That(server.AddressSpace.Browse(Description(UaBrowseResultMasks.All))[1].BrowseName.Name, Is.EqualTo("Changed"));
    }

    /// <summary>本地和远程条目跨页后保持掩码字段、展开身份及原始顺序。</summary>
    [TestCase(0u)]
    [TestCase(UaBrowseResultMasks.All)]
    [TestCase(UaBrowseResultMasks.NodeClass)]
    [TestCase(UaBrowseResultMasks.TypeDefinition | UaBrowseResultMasks.DisplayName)]
    public async Task MixedTargetsKeepResultMaskAndFullRemoteIdentity(uint mask)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        Install(server.AddressSpace, 2);
        Assert.That(server.AddressSpace.AddReference(new AddReferencesItem { SourceNodeId = Root, ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true, TargetServerUri = "urn:remote-browse", TargetNodeId = new UaExpandedNodeId(new UaNodeId("remote"), "urn:remote-model"),
            TargetNodeClass = NodeClass.Object }), Is.EqualTo(UaStatusCodes.Good));
        var expected = server.AddressSpace.Browse(Description(mask));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var page = (await client.BrowseAsync(Request(mask), timeout.Token)).Results!.Single();
        var actual = new List<ReferenceDescription>();
        while (true)
        {
            Assert.That(page.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            actual.AddRange(page.References!);
            if (page.ContinuationPoint is not { } token) break;
            page = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { token } }, timeout.Token)).Results!.Single();
        }
        Assert.That(actual, Has.Count.EqualTo(expected.Length));
        for (var index = 0; index < actual.Count; index++) AssertFields(actual[index], expected[index]);
    }

    /// <summary>本地与远程段边界均按真实结果数量推进，跨段和两类交界不重复或遗漏条目。</summary>
    [Test]
    public async Task LocalAndRemoteBlockBoundariesKeepExactOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        Install(server.AddressSpace, 513);
        for (var index = 0; index < 513; index++)
            Assert.That(server.AddressSpace.AddReference(new AddReferencesItem { SourceNodeId = Root, ReferenceTypeId = UaNodeIds.HasComponent,
                IsForward = true, TargetServerUri = "urn:remote-browse", TargetNodeId = new UaExpandedNodeId(new UaNodeId((uint)(10000 + index)), "urn:remote-model"),
                TargetNodeClass = NodeClass.Object }), Is.EqualTo(UaStatusCodes.Good));
        var expected = server.AddressSpace.Browse(Description(UaBrowseResultMasks.All));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = Request(UaBrowseResultMasks.All);
        request.RequestedMaxReferencesPerNode = 256;
        var page = (await client.BrowseAsync(request, timeout.Token)).Results!.Single();
        var offset = 0;
        while (true)
        {
            Assert.That(page.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            foreach (var reference in page.References!) AssertFields(reference, expected[offset++]);
            if (page.ContinuationPoint is not { } token) break;
            page = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { token } }, timeout.Token)).Results!.Single();
        }
        Assert.That(offset, Is.EqualTo(1026));
    }

    /// <summary>预算包含真实网络和全部线程分配，旧版全量DTO即使只取第一页也会超过宽松上限。</summary>
    [Test]
    public async Task WideFirstPageDoesNotAllocateAllProtocolDescriptions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        Install(server.AddressSpace, 4096);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = Request(UaBrowseResultMasks.All);
        request.RequestedMaxReferencesPerNode = 16;
        for (var index = 0; index < 3; index++) await FirstPageAndRelease(client, request, timeout.Token);
        var before = GC.GetTotalAllocatedBytes(true);
        for (var index = 0; index < 4; index++) await FirstPageAndRelease(client, request, timeout.Token);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Assert.That(allocated / 4, Is.LessThan(500_000));
    }

    /// <summary>消费真实首包并显式释放续点，避免测试遗留快照影响下一次分配。</summary>
    private static async Task FirstPageAndRelease(UaClient client, BrowseRequest request, CancellationToken cancellation)
    {
        var result = (await client.BrowseAsync(request, cancellation)).Results!.Single();
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.References, Has.Length.EqualTo(16));
        Assert.That(result.References![0].NodeId.NodeId, Is.EqualTo(Id(0)));
        Assert.That(result.References[^1].NodeId.NodeId, Is.EqualTo(Id(15)));
        Assert.That(result.ContinuationPoint, Has.Length.EqualTo(16));
        var released = (await client.BrowseNextAsync(new BrowseNextRequest { ReleaseContinuationPoints = true,
            ContinuationPoints = new[] { result.ContinuationPoint! } }, cancellation)).Results!.Single();
        Assert.That(released.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>逐字段核验协议内容，计数相等不能替代字段快照正确性。</summary>
    private static void AssertFields(ReferenceDescription actual, ReferenceDescription expected)
    {
        Assert.That(actual.NodeId, Is.EqualTo(expected.NodeId));
        Assert.That(actual.ReferenceTypeId, Is.EqualTo(expected.ReferenceTypeId));
        Assert.That(actual.IsForward, Is.EqualTo(expected.IsForward));
        Assert.That(actual.NodeClass, Is.EqualTo(expected.NodeClass));
        Assert.That(actual.BrowseName, Is.EqualTo(expected.BrowseName));
        Assert.That(actual.DisplayName, Is.EqualTo(expected.DisplayName));
        Assert.That(actual.TypeDefinition, Is.EqualTo(expected.TypeDefinition));
    }

    /// <summary>业务标识与标准节点不重叠，保持结果顺序易于核对。</summary>
    private static UaNodeId Id(int index) => new((uint)(20000 + index), 1);

    /// <summary>通过正式事务安装整个固定图，准备成本位于测量之外。</summary>
    private static void Install(UaAddressSpace space, int count)
    {
        var nodes = new UaNode[count + 1];
        var references = new UaModelReference[count];
        nodes[0] = new UaNode(Root, NodeClass.Object, new(1, "Root"), new("Root"));
        for (var index = 0; index < count; index++)
        {
            nodes[index + 1] = new UaNode(Id(index), NodeClass.Object, new(1, "Target" + index), new("Display" + index),
                typeDefinition: UaNodeIds.BaseObjectType, options: new UaNodeOptions
                { WriteMask = (uint)(AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName),
                    UserWriteMask = (uint)(AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName) });
            references[index] = new UaModelReference(Root, UaNodeIds.HasComponent, Id(index));
        }
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: nodes, addedReferences: references));
    }

    /// <summary>使用同一描述比较直接查询与真实分页响应。</summary>
    private static BrowseDescription Description(uint mask) => new() { NodeId = Root, BrowseDirection = BrowseDirection.Forward,
        ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = mask };

    /// <summary>小页保证本地和远程字段均经续点路径返回。</summary>
    private static BrowseRequest Request(uint mask) => new() { RequestedMaxReferencesPerNode = 1, NodesToBrowse = new[] { Description(mask) } };
}
