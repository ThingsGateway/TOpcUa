using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实TCP分页保持首次字段与当前目标授权，宽节点首包不建立所有协议对象。</summary>
[NonParallelizable]
public sealed class BrowseSnapshotTests
{
    /// <summary>固定业务根仅包含本夹具显式添加的关系。</summary>
    private static readonly UaNodeId Root = new("snapshot-root", 1);

    /// <summary>无关模型更新后重复捕获宽节点不再按会话复制完整字段，查询结果仍保持原顺序。</summary>
    [Test]
    public void WideSnapshotsAreSharedAcrossUnrelatedModelChanges()
    {
        var space = new UaAddressSpace("urn:browse-cache");
        Install(space, 4096);
        var description = Description(UaBrowseResultMasks.All);
        var first = space.CaptureBrowse(description, null, 1);
        var unrelated = new UaNode(new UaNodeId("unrelated", 1), NodeClass.Object, new(1, "Unrelated"), new("Unrelated"));
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { unrelated }));
        space.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, unrelated.NodeId);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var last = default(UaBrowseSnapshot);
        for (var index = 0; index < 128; index++) last = space.CaptureBrowse(description, null, 1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.LessThan(16_384), "Repeated sessions must reuse the wide snapshot.");
        Assert.That(last.Length, Is.EqualTo(4096));
        AssertFields(last.Description(4095), first.Description(4095));
        var masked = space.CaptureBrowse(Description(UaBrowseResultMasks.NodeClass), null, 2);
        Assert.That(masked.Description(1).BrowseName, Is.EqualTo(default(UaQualifiedName)));
        var complete = space.CaptureBrowse(description, null, 4096);
        complete.Descriptions![1].BrowseName = new(1, "Client mutation");
        Assert.That(space.CaptureBrowse(description, null, 1).Description(1).BrowseName.Name, Is.EqualTo("Target1"));
    }

    /// <summary>各公开变更入口使新查询看到新字段或关系，已交付快照始终保留原内容。</summary>
    [TestCase("reference")]
    [TestCase("transaction")]
    [TestCase("metadata")]
    [TestCase("write")]
    [TestCase("replace")]
    [TestCase("remove")]
    public void WideSnapshotInvalidationPreservesPreviouslyCapturedFields(string mutation)
    {
        var space = new UaAddressSpace("urn:browse-invalidation");
        Install(space, 513);
        var description = Description(UaBrowseResultMasks.All);
        var first = space.CaptureBrowse(description, null, 1);
        var expected = first.Description(1);
        var added = new UaNode(Id(513), NodeClass.Object, new(1, "Extra"), new("Extra"));
        switch (mutation)
        {
            case "reference":
                space.AddNode(added);
                space.AddReference(Root, UaNodeIds.HasComponent, added.NodeId);
                break;
            case "transaction":
                space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { added },
                    addedReferences: new[] { new UaModelReference(Root, UaNodeIds.HasComponent, added.NodeId) }));
                break;
            case "metadata":
                Assert.That(space.TryGetNode(Id(1), out var target), Is.True);
                Assert.That(space.UpdateMetadata(target!, new UaNodeMetadataUpdate { DisplayName = new("Updated") }), Is.EqualTo(UaStatusCodes.Good));
                break;
            case "write":
                Assert.That(space.WriteAttribute(new WriteValue
                {
                    NodeId = Id(1),
                    AttributeId = UaAttributeIds.DisplayName,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Updated")))
                },
                    DateTime.UtcNow, null), Is.EqualTo(UaStatusCodes.Good));
                break;
            case "replace":
                Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = Id(1), DeleteTargetReferences = false }), Is.EqualTo(UaStatusCodes.Good));
                space.AddNode(new UaNode(Id(1), NodeClass.Object, new(1, "Replacement"), new("Updated")));
                break;
            case "remove":
                Assert.That(space.DeleteReference(new DeleteReferencesItem
                {
                    SourceNodeId = Root,
                    ReferenceTypeId = UaNodeIds.HasComponent,
                    TargetNodeId = new UaExpandedNodeId(Id(1)),
                    IsForward = true,
                    DeleteBidirectional = true
                }), Is.EqualTo(UaStatusCodes.Good));
                break;
        }
        var current = space.CaptureBrowse(description, null, 1);
        AssertFields(first.Description(1), expected);
        Assert.That(first.Length, Is.EqualTo(513));
        if (mutation is "reference" or "transaction")
        {
            Assert.That(current.Length, Is.EqualTo(514));
            Assert.That(current.Description(513).NodeId.NodeId, Is.EqualTo(added.NodeId));
        }
        else if (mutation == "remove")
        {
            Assert.That(current.Length, Is.EqualTo(512));
            Assert.That(current.Description(1).NodeId.NodeId, Is.EqualTo(Id(2)));
        }
        else Assert.That(current.Description(1).DisplayName.Text, Is.EqualTo("Updated"));
    }

    /// <summary>两个真实会话共用字段快照，各自续点在改名后仍读旧字段，新查询读取当前字段。</summary>
    [Test]
    public async Task SharedWideSnapshotKeepsIndependentSessionContinuations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new UaServer();
        Install(server.AddressSpace, 513);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var firstClient = new UaClient();
        await using var secondClient = new UaClient();
        await firstClient.ConnectAsync(endpoint, timeout.Token);
        await firstClient.OpenSessionAsync(timeout.Token);
        await secondClient.ConnectAsync(endpoint, timeout.Token);
        await secondClient.OpenSessionAsync(timeout.Token);
        var first = (await firstClient.BrowseAsync(Request(UaBrowseResultMasks.All), timeout.Token)).Results!.Single();
        var second = (await secondClient.BrowseAsync(Request(UaBrowseResultMasks.All), timeout.Token)).Results!.Single();
        var rejected = (await secondClient.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That(server.AddressSpace.TryGetNode(Id(1), out var target), Is.True);
        Assert.That(server.AddressSpace.UpdateMetadata(target!, new UaNodeMetadataUpdate { BrowseName = new(1, "Updated") }), Is.EqualTo(UaStatusCodes.Good));
        var firstNext = (await firstClient.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        var secondNext = (await secondClient.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { second.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        Assert.That(firstNext.References!.Single().BrowseName.Name, Is.EqualTo("Target1"));
        Assert.That(secondNext.References!.Single().BrowseName.Name, Is.EqualTo("Target1"));
        var fresh = (await firstClient.BrowseAsync(Request(UaBrowseResultMasks.All), timeout.Token)).Results!.Single();
        var freshNext = (await firstClient.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { fresh.ContinuationPoint! } }, timeout.Token)).Results!.Single();
        Assert.That(freshNext.References!.Single().BrowseName.Name, Is.EqualTo("Updated"));
    }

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
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue
        {
            NodeId = Id(1),
            AttributeId = UaAttributeIds.BrowseName,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Changed")))
        },
            DateTime.UtcNow, null), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(server.AddressSpace.WriteAttribute(new WriteValue
        {
            NodeId = Id(1),
            AttributeId = UaAttributeIds.DisplayName,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Changed display")))
        },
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
        Assert.That(server.AddressSpace.AddReference(new AddReferencesItem
        {
            SourceNodeId = Root,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            TargetServerUri = "urn:remote-browse",
            TargetNodeId = new UaExpandedNodeId(new UaNodeId("remote"), "urn:remote-model"),
            TargetNodeClass = NodeClass.Object
        }), Is.EqualTo(UaStatusCodes.Good));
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
            Assert.That(server.AddressSpace.AddReference(new AddReferencesItem
            {
                SourceNodeId = Root,
                ReferenceTypeId = UaNodeIds.HasComponent,
                IsForward = true,
                TargetServerUri = "urn:remote-browse",
                TargetNodeId = new UaExpandedNodeId(new UaNodeId((uint)(10000 + index)), "urn:remote-model"),
                TargetNodeClass = NodeClass.Object
            }), Is.EqualTo(UaStatusCodes.Good));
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
        var released = (await client.BrowseNextAsync(new BrowseNextRequest
        {
            ReleaseContinuationPoints = true,
            ContinuationPoints = new[] { result.ContinuationPoint! }
        }, cancellation)).Results!.Single();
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
                {
                    WriteMask = (uint)(AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName),
                    UserWriteMask = (uint)(AttributeWriteMask.BrowseName | AttributeWriteMask.DisplayName)
                });
            references[index] = new UaModelReference(Root, UaNodeIds.HasComponent, Id(index));
        }
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: nodes, addedReferences: references));
    }

    /// <summary>使用同一描述比较直接查询与真实分页响应。</summary>
    private static BrowseDescription Description(uint mask) => new()
    {
        NodeId = Root,
        BrowseDirection = BrowseDirection.Forward,
        ReferenceTypeId = UaNodeIds.HasComponent,
        ResultMask = mask
    };

    /// <summary>小页保证本地和远程字段均经续点路径返回。</summary>
    private static BrowseRequest Request(uint mask) => new() { RequestedMaxReferencesPerNode = 1, NodesToBrowse = new[] { Description(mask) } };
}
