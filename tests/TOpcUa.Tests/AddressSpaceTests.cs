using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过公开地址空间与真实服务验证引用继承、浏览字段和多分支路径解析。
/// </summary>
public sealed class AddressSpaceTests
{
    /// <summary>两种方向的单向残留边都随目标删除退场，保留目标引用后重建节点仍能清理原来的入边。</summary>
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void DeletingNodeCleansUnpairedIncomingReferences(bool forward, bool recreate)
    {
        var space = new UaAddressSpace("urn:unpaired-delete");
        var parent = new UaNodeId(100, 1);
        var child = new UaNodeId(101, 1);
        AddObject(space, 100, "Parent");
        AddObject(space, 101, "Child");
        space.AddReference(parent, UaNodeIds.HasComponent, child);
        var deleted = forward ? child : parent;
        var survivor = forward ? parent : child;
        Assert.That(space.DeleteReference(new()
        {
            SourceNodeId = deleted,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = !forward,
            TargetNodeId = new UaExpandedNodeId(survivor),
            DeleteBidirectional = false
        }), Is.EqualTo(UaStatusCodes.Good));
        var browse = new BrowseDescription
        {
            NodeId = survivor,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Both,
            ResultMask = UaBrowseResultMasks.All
        };
        if (recreate)
        {
            Assert.That(space.DeleteNode(new() { NodeId = deleted, DeleteTargetReferences = false }), Is.EqualTo(UaStatusCodes.Good));
            AddObject(space, forward ? 101u : 100u, "Recreated");
            Assert.That(space.Browse(browse).Select(static item => item.NodeId.NodeId), Is.EqualTo(new[] { deleted }));
        }
        Assert.That(space.DeleteNode(new() { NodeId = deleted, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(browse), Is.Empty);
    }

    /// <summary>失败事务不得消费原图的单向入边索引，后续正式删除仍须清理关联节点。</summary>
    [Test]
    public void FailedDeletionTransactionPreservesUnpairedIncomingReferences()
    {
        var space = new UaAddressSpace("urn:unpaired-rollback");
        var parent = new UaNodeId(100, 1);
        var child = new UaNodeId(101, 1);
        AddObject(space, 100, "Parent");
        AddObject(space, 101, "Child");
        space.AddReference(parent, UaNodeIds.HasComponent, child);
        Assert.That(space.DeleteReference(new()
        {
            SourceNodeId = child,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = false,
            TargetNodeId = new UaExpandedNodeId(parent)
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { child },
            addedReferences: new[] { new UaModelReference(parent, UaNodeIds.HasComponent, child) })));
        Assert.That(space.Browse(new BrowseDescription { NodeId = parent, ReferenceTypeId = UaNodeIds.HasComponent }), Has.Length.EqualTo(1));
        Assert.That(space.DeleteNode(new() { NodeId = child, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(new BrowseDescription { NodeId = parent, ReferenceTypeId = UaNodeIds.HasComponent }), Is.Empty);
    }

    /// <summary>大目录重复追加、单向删除、节点重建与双向修复保持有序且唯一的可观察引用。</summary>
    [Test]
    public void HighFanoutReferencesSurvivePartialDeletionAndNodeRecreation()
    {
        var space = new UaAddressSpace("urn:fanout");
        var parent = new UaNodeId(100, 1);
        AddObject(space, 100, "Parent");
        for (uint id = 101; id <= 164; id++)
        {
            AddObject(space, id, "Child" + id);
            space.AddReference(parent, UaNodeIds.HasComponent, new UaNodeId(id, 1));
        }
        var query = new BrowseDescription { NodeId = parent, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All };
        var expected = Enumerable.Range(101, 64).Select(static id => new UaNodeId((uint)id, 1)).ToArray();
        foreach (var child in expected) space.AddReference(parent, UaNodeIds.HasComponent, child);
        Assert.That(space.Browse(query).Select(static item => item.NodeId.NodeId), Is.EqualTo(expected));
        Assert.That(space.DeleteReference(new()
        {
            SourceNodeId = parent,
            ReferenceTypeId = UaNodeIds.HasComponent,
            TargetNodeId = new UaExpandedNodeId(expected[0]),
            IsForward = true,
            DeleteBidirectional = false
        }), Is.EqualTo(UaStatusCodes.Good));
        space.AddReference(parent, UaNodeIds.HasComponent, expected[0]);
        Assert.That(space.Browse(query), Has.Length.EqualTo(64));
        Assert.That(space.DeleteNode(new() { NodeId = expected[1], DeleteTargetReferences = false }), Is.EqualTo(UaStatusCodes.Good));
        AddObject(space, 102, "Recreated");
        space.AddReference(parent, UaNodeIds.HasComponent, expected[1]);
        Assert.That(space.Browse(query), Has.Length.EqualTo(64));
        var inverse = new BrowseDescription
        {
            NodeId = expected[1],
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Inverse,
            ResultMask = UaBrowseResultMasks.All
        };
        Assert.That(space.Browse(inverse).Select(static item => item.NodeId.NodeId), Is.EqualTo(new[] { parent }));
        Assert.That(space.DeleteNode(new() { NodeId = parent, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(inverse), Is.Empty);
    }

    /// <summary>失败事务不能把尚未发布的引用带入原图查重集合，后继合法追加仍须实际建立双向关系。</summary>
    [Test]
    public void FailedHighFanoutTransactionDoesNotPublishReferenceMembership()
    {
        var space = new UaAddressSpace("urn:fanout-rollback");
        var parent = new UaNodeId(100, 1);
        AddObject(space, 100, "Parent");
        for (uint id = 101; id <= 165; id++)
        {
            AddObject(space, id, "Child" + id);
            if (id < 165) space.AddReference(parent, UaNodeIds.HasComponent, new UaNodeId(id, 1));
        }
        var child = new UaNodeId(165, 1);
        var query = new BrowseDescription { NodeId = parent, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All };
        var update = new UaAddressSpaceUpdate(addedReferences: new[]
        {
            new UaModelReference(parent, UaNodeIds.HasComponent, child),
            new UaModelReference(parent, UaNodeIds.HasComponent, new UaNodeId(999999, 1))
        });
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(update))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        Assert.That(space.Browse(query), Has.Length.EqualTo(64));
        space.AddReference(parent, UaNodeIds.HasComponent, child);
        Assert.That(space.Browse(query), Has.Length.EqualTo(65));
        Assert.That(space.Browse(query).Count(item => item.NodeId.NodeId == child), Is.EqualTo(1));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { new UaModelReference(parent, UaNodeIds.HasComponent, child) }));
        Assert.That(space.Browse(query), Has.Length.EqualTo(64));
        space.AddReference(parent, UaNodeIds.HasComponent, child);
        Assert.That(space.Browse(query), Has.Length.EqualTo(65));
    }

    /// <summary>
    /// 标准与自定义引用的多级父链参与筛选，ResultMask 只裁剪可选字段，目标标识始终返回。
    /// </summary>
    [Test]
    public void BrowseRespectsReferenceInheritanceAndResultMask()
    {
        var space = new UaAddressSpace("urn:test");
        AddObject(space, 100, "Parent");
        AddObject(space, 101, "First");
        AddObject(space, 102, "Second");
        space.AddNode(new UaNode(new UaNodeId(300, 1), NodeClass.ReferenceType,
            new UaQualifiedName(1, "CustomComponent"), new UaLocalizedText("CustomComponent")));
        space.AddReference(UaNodeIds.HasComponent, UaNodeIds.HasSubtype, new UaNodeId(300, 1));
        space.AddReference(new UaNodeId(100, 1), UaNodeIds.HasOrderedComponent, new UaNodeId(101, 1));
        space.AddReference(new UaNodeId(100, 1), new UaNodeId(300, 1), new UaNodeId(102, 1));
        var description = new BrowseDescription
        {
            NodeId = new UaNodeId(100, 1),
            ReferenceTypeId = UaNodeIds.Aggregates,
            IncludeSubtypes = true,
            ResultMask = 12
        };
        var results = space.Browse(description);
        Assert.That(results.Select(value => value.NodeId.NodeId), Is.EqualTo(new[] { new UaNodeId(101, 1), new UaNodeId(102, 1) }));
        Assert.That(results.Select(value => value.BrowseName.Name), Is.EqualTo(new[] { "First", "Second" }));
        Assert.That(results.All(value => value.NodeClass == NodeClass.Object && value.ReferenceTypeId.IsNull
            && !value.IsForward && value.DisplayName.Text == null && value.TypeDefinition.NodeId.IsNull), Is.True);
        description.IncludeSubtypes = false;
        Assert.That(space.Browse(description), Is.Empty);
        description.IncludeSubtypes = true;
        description.ResultMask = 63;
        var complete = space.Browse(description);
        Assert.That(complete[0].ReferenceTypeId, Is.EqualTo(UaNodeIds.HasOrderedComponent));
        Assert.That(complete[0].IsForward, Is.True);
        Assert.That(complete[0].DisplayName.Text, Is.EqualTo("First"));
        Assert.That(complete[0].TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.FolderType));
        Assert.That(Assert.Throws<UaException>(() => space.AddReference(new UaNodeId(300, 1), UaNodeIds.HasSubtype, UaNodeIds.HasComponent))!
            .StatusCode, Is.EqualTo(UaStatusCodes.BadReferenceNotAllowed));
        Assert.That(space.Browse(description), Has.Length.EqualTo(2));
        description.BrowseDirection = (BrowseDirection)3;
        Assert.That(Assert.Throws<UaException>(() => space.Browse(description))!.StatusCode, Is.EqualTo(UaStatusCodes.BadBrowseDirectionInvalid));
    }

    /// <summary>
    /// 同名路径可以分支和汇合，限定名称区分命名空间，逆向路径保留全部完整目标。
    /// </summary>
    [Test]
    public void TranslateResolvesMultipleBranchesAndDeduplicatesConvergingTargets()
    {
        var space = new UaAddressSpace("urn:test");
        AddObject(space, 100, "Parent");
        AddObject(space, 101, "Branch");
        AddObject(space, 102, "Branch");
        AddObject(space, 103, "Leaf");
        space.AddReference(new UaNodeId(100, 1), UaNodeIds.HasComponent, new UaNodeId(101, 1));
        space.AddReference(new UaNodeId(100, 1), UaNodeIds.HasOrderedComponent, new UaNodeId(102, 1));
        space.AddReference(new UaNodeId(101, 1), UaNodeIds.HasProperty, new UaNodeId(103, 1));
        space.AddReference(new UaNodeId(102, 1), UaNodeIds.HasProperty, new UaNodeId(103, 1));
        var result = space.Translate(new BrowsePath
        {
            StartingNode = new UaNodeId(100, 1),
            RelativePath = new RelativePath
            {
                Elements = new[]
                {
                    new RelativePathElement { ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true, TargetName = new UaQualifiedName(1, "Branch") },
                    new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, TargetName = new UaQualifiedName(1, "Leaf") }
                }
            }
        });
        Assert.That(result.StatusCode, Is.Zero);
        Assert.That(result.Targets, Has.Length.EqualTo(1));
        Assert.That(result.Targets![0].TargetId.NodeId, Is.EqualTo(new UaNodeId(103, 1)));
        Assert.That(result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
        var reverse = space.Translate(new BrowsePath
        {
            StartingNode = new UaNodeId(103, 1),
            RelativePath = new RelativePath
            {
                Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.Aggregates, IsInverse = true,
                    IncludeSubtypes = true, TargetName = new UaQualifiedName(1, "Branch") } }
            }
        });
        Assert.That(reverse.StatusCode, Is.Zero);
        Assert.That(reverse.Targets!.Select(value => value.TargetId.NodeId), Is.EquivalentTo(new[] { new UaNodeId(101, 1), new UaNodeId(102, 1) }));
        var missing = PathTo(new UaNodeId(100, 1), new UaQualifiedName(0, "Branch"));
        Assert.That(space.Translate(missing).StatusCode, Is.EqualTo(UaStatusCodes.BadNoMatch));
    }

    /// <summary>
    /// 路径服务按操作返回成功、缺失、空路径与非法名称，错误不会使后续合法服务失效。
    /// </summary>
    [Test]
    public async Task TranslateServicePreservesMixedResultsAndPathValidation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var endpoint = $"opc.tcp://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}/paths";
        socket.Stop();
        await using var server = new UaServer();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[]
            {
                PathTo(UaNodeIds.RootFolder, new UaQualifiedName(0, "Objects")),
                PathTo(UaNodeIds.RootFolder, new UaQualifiedName(0, "Missing")),
                new BrowsePath { StartingNode = UaNodeIds.RootFolder, RelativePath = new RelativePath() },
                PathTo(UaNodeIds.RootFolder, default),
                PathTo(new UaNodeId(9999, 1), new UaQualifiedName(0, "Objects"))
            }
        }, timeout.Token);
        Assert.That(response.Results!.Select(value => value.StatusCode), Is.EqualTo(new uint[] { 0, UaStatusCodes.BadNoMatch, UaStatusCodes.BadNothingToDo, UaStatusCodes.BadBrowseNameInvalid, UaStatusCodes.BadNodeIdUnknown }));
        Assert.That(response.Results![0].Targets![0].TargetId.NodeId, Is.EqualTo(UaNodeIds.ObjectsFolder));
        var deep = new BrowsePath
        {
            StartingNode = UaNodeIds.RootFolder,
            RelativePath = new RelativePath { Elements = Enumerable.Repeat(new RelativePathElement { TargetName = new UaQualifiedName(0, "Objects") }, 101).ToArray() }
        };
        Assert.That(server.AddressSpace.Translate(deep).StatusCode, Is.EqualTo(UaStatusCodes.BadQueryTooComplex));
        var verified = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] { PathTo(UaNodeIds.RootFolder, new UaQualifiedName(0, "Objects")) }
        }, timeout.Token);
        Assert.That(verified.Results![0].StatusCode, Is.Zero);
        Assert.That(verified.Results[0].Targets![0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
    }

    /// <summary>
    /// 建立具有统一对象类型的测试节点，引用仍由每个用例显式声明。
    /// </summary>
    private static void AddObject(UaAddressSpace space, uint id, string name)
    {
        space.AddNode(new UaNode(new UaNodeId(id, 1), NodeClass.Object, new UaQualifiedName(1, name),
            new UaLocalizedText(name), typeDefinition: UaNodeIds.FolderType));
    }

    /// <summary>
    /// 构造一段路径，不隐式设置引用筛选，验证空引用类型的任意匹配语义。
    /// </summary>
    private static BrowsePath PathTo(UaNodeId start, UaQualifiedName name)
    {
        return new BrowsePath
        {
            StartingNode = start,
            RelativePath = new RelativePath { Elements = new[] { new RelativePathElement { TargetName = name } } }
        };
    }
}
