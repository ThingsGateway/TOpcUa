using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过当前模型图和真实 TCP 验证视图成员、参数错误以及分页快照，不把视图节点存在当作浏览成功。
/// </summary>
public sealed class ViewBrowseTests
{
    /// <summary>
    /// 视图根与成员使用字符串身份，避免应用节点和标准标识混淆。
    /// </summary>
    private static readonly UaNodeId View = new("test-view", 1);

    /// <summary>
    /// 被视图显式包含的起始对象。
    /// </summary>
    private static readonly UaNodeId Parent = new("parent", 1);

    /// <summary>
    /// 第一条可分页的层级边的目标。
    /// </summary>
    private static readonly UaNodeId First = new("first", 1);

    /// <summary>
    /// 第二条可分页的层级边的目标。
    /// </summary>
    private static readonly UaNodeId Second = new("second", 1);

    /// <summary>
    /// 仅通过非层级引用可到达，不应被视图闭包包含。
    /// </summary>
    private static readonly UaNodeId Outside = new("outside", 1);

    /// <summary>
    /// 图中的环和菱形必须有限结束；反向边、外部目标与非成员的过滤保留准确方向和身份。
    /// </summary>
    [Test]
    public void ViewMembersFollowHierarchicalClosureAndExcludeUnrelatedReferences()
    {
        var space = new UaAddressSpace("urn:view-tests");
        Install(space);
        var view = new ViewDescription { ViewId = View };
        var results = space.Browse(Description(Parent), view);
        Assert.That(results.Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { First, Second }));
        Assert.That(results.All(item => item.IsForward && item.ReferenceTypeId == UaNodeIds.HasComponent), Is.True);
        var inverse = Description(Parent);
        inverse.BrowseDirection = BrowseDirection.Inverse;
        Assert.That(space.Browse(inverse, view).Select(item => item.NodeId.NodeId), Is.EquivalentTo(new[] { View, First }));
        Assert.That(Assert.Throws<UaException>(() => space.Browse(Description(Outside), view))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeNotInView));
        Assert.That(space.Browse(Description(Parent)).Select(item => item.NodeId.NodeId), Does.Contain(Outside));
        var external = new AddReferencesItem
        {
            SourceNodeId = First,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetServerUri = "urn:remote",
            TargetNodeId = new UaExpandedNodeId(new UaNodeId("remote"), "urn:remote:model"),
            TargetNodeClass = NodeClass.Object
        };
        Assert.That(space.AddReference(external), Is.EqualTo(UaStatusCodes.Good));
        var remote = space.Browse(Description(First), view).Single(item => item.NodeId.ServerIndex != 0);
        Assert.That(remote.NodeId, Is.EqualTo(new UaExpandedNodeId(new UaNodeId("remote"), "urn:remote:model", 1)));
        Assert.That(remote.NodeClass, Is.EqualTo(NodeClass.Object));
    }

    /// <summary>
    /// 第一页后的模型变化不能篡改旧续点结果，新 Browse 则必须读取新的视图闭包。
    /// </summary>
    [Test]
    public async Task ViewPagesKeepTheirOriginalResultsAndNewBrowseUsesTheCurrentModel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        Install(server.AddressSpace);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.BrowseAsync(new BrowseRequest
        {
            View = new ViewDescription { ViewId = View },
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { Description(Parent), Description(Outside) }
        }, timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNodeNotInView }));
        Assert.That(response.Results![0].References!.Single().NodeId.NodeId, Is.EqualTo(First));
        var continuation = response.Results[0].ContinuationPoint;
        Assert.That(continuation, Is.Not.Null.And.Not.Empty);
        Assert.That(server.AddressSpace.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = Parent,
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            TargetNodeId = new UaExpandedNodeId(Second),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        var next = await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation! } }, timeout.Token);
        Assert.That(next.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(next.Results[0].References!.Single().NodeId.NodeId, Is.EqualTo(Second));
        Assert.That(next.Results[0].ContinuationPoint, Is.Null);
        Assert.That((await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation! } }, timeout.Token)).Results![0].StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        response = await client.BrowseAsync(new BrowseRequest
        {
            View = new ViewDescription { ViewId = View },
            NodesToBrowse = new[] { Description(Parent), Description(Second) }
        }, timeout.Token);
        Assert.That(response.Results![0].References!.Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { First }));
        Assert.That(response.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNodeNotInView));
    }

    /// <summary>
    /// 错误视图、互斥选择和不可用版本都必须成为服务故障，后继无视图浏览仍正常。
    /// </summary>
    [TestCase("none", true, true, UaStatusCodes.BadViewParameterMismatch, TestName = "ViewParameters_NoIdBothSelectors")]
    [TestCase("view", true, true, UaStatusCodes.BadViewParameterMismatch, TestName = "ViewParameters_BothSelectors")]
    [TestCase("none", true, false, UaStatusCodes.BadViewTimestampInvalid, TestName = "ViewParameters_NoIdTimestamp")]
    [TestCase("none", false, true, UaStatusCodes.BadViewVersionInvalid, TestName = "ViewParameters_NoIdVersion")]
    [TestCase("view", true, false, UaStatusCodes.BadViewTimestampInvalid, TestName = "ViewParameters_UnavailableTimestamp")]
    [TestCase("view", false, true, UaStatusCodes.BadViewVersionInvalid, TestName = "ViewParameters_UnavailableVersion")]
    [TestCase("missing", false, false, UaStatusCodes.BadViewIdUnknown, TestName = "ViewParameters_UnknownId")]
    [TestCase("object", false, false, UaStatusCodes.BadViewIdUnknown, TestName = "ViewParameters_ObjectId")]
    public async Task InvalidViewParametersDoNotPoisonTheSession(string identity, bool time, bool version, uint expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        Install(server.AddressSpace);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var view = new ViewDescription
        {
            ViewId = identity switch { "none" => default, "view" => View, "object" => Parent, _ => new UaNodeId("missing", 1) },
            Timestamp = time ? DateTime.UnixEpoch : DateTime.MinValue,
            ViewVersion = version ? 1u : 0
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.BrowseAsync(new BrowseRequest
        {
            View = view,
            NodesToBrowse = new[] { Description(Parent) }
        }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
        var ordinary = await client.BrowseAsync(new BrowseRequest { NodesToBrowse = new[] { Description(Parent) } }, timeout.Token);
        Assert.That(ordinary.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(ordinary.Results[0].References!.Select(item => item.NodeId.NodeId), Does.Contain(Outside));
    }

    /// <summary>
    /// 节点和引用全部使用公开模型 API 安装，环仅存在于实例图，不破坏类型单亲约束。
    /// </summary>
    private static void Install(UaAddressSpace space)
    {
        space.AddNode(new UaNode(View, NodeClass.View, new UaQualifiedName(1, "View"), new UaLocalizedText("View")));
        foreach (var id in new[] { Parent, First, Second, Outside })
        {
            space.AddNode(new UaNode(id, NodeClass.Object, new UaQualifiedName(1, id.StringIdentifier), new UaLocalizedText(id.StringIdentifier)));
        }
        space.AddReference(View, UaNodeIds.Organizes, Parent);
        space.AddReference(Parent, UaNodeIds.HasComponent, First);
        space.AddReference(Parent, UaNodeIds.HasComponent, Second);
        space.AddReference(First, UaNodeIds.HasComponent, Parent);
        space.AddReference(Second, UaNodeIds.HasComponent, First);
        space.AddReference(Parent, UaNodeIds.GeneratesEvent, Outside);
    }

    /// <summary>
    /// 不限制引用类型以验证视图本身排除非成员，而不是测试筛选器提前隐藏目标。
    /// </summary>
    private static BrowseDescription Description(UaNodeId id) => new()
    {
        NodeId = id,
        BrowseDirection = BrowseDirection.Forward,
        ResultMask = UaBrowseResultMasks.All
    };
}
